using System.Collections.Concurrent;

namespace Acta;

internal sealed partial class RuntimeJobContext
{
    // Safely under the 1,000-row batch ceiling and SQL Server's 5,000-lock escalation threshold (even with tags).
    private const int MaxChildBatchRows = 500;

    private protected override Task<EnqueueJobResponse> EnqueueChildCoreAsync<TInput>(
        TInput input,
        JobEnqueueOptions options,
        CancellationToken ct
    ) => RememberChildAsync(FencedAsync(() => jobOperations.EnqueueChildAsync(input, options, Fence, ct)), options.IdempotencyKey);

    private protected override Task<EnqueueJobResponse> EnqueueChildCoreAsync(EnqueueJobRequest request, CancellationToken ct) =>
        RememberChildAsync(FencedAsync(() => jobOperations.EnqueueChildAsync(request, Fence, ct)), request.IdempotencyKey);

    private protected override Task<EnqueueJobResponse> EnqueueChildCallCoreAsync<TInput>(
        JobRoute route,
        TInput input,
        JobEnqueueOptions options,
        CancellationToken ct
    ) => RememberChildAsync(FencedAsync(() => jobOperations.EnqueueChildAsync(route, input, options, Fence, ct)), options.IdempotencyKey);

    private protected override async Task<IReadOnlyList<EnqueueJobResponse>> EnqueueChildBatchCoreAsync<TInput>(
        IReadOnlyList<(TInput Input, JobEnqueueOptions Options)> children,
        CancellationToken ct
    )
    {
        var results = new EnqueueJobResponse[children.Count];
        var offset = 0;
        EnqueueJobRequest? pending = null;

        while (offset < children.Count)
        {
            var chunkStart = offset;
            var chunk = new List<EnqueueJobRequest>(Math.Min(MaxChildBatchRows, children.Count - offset));
            long chunkPayloadBytes = 0;

            while (offset < children.Count && chunk.Count < MaxChildBatchRows)
            {
                var request = pending ?? jobOperations.BuildChildRequest(children[offset].Input, children[offset].Options);
                pending = null;
                var payloadBytes = request.Input.Data.Length;
                if (chunk.Count > 0 && chunkPayloadBytes + payloadBytes > JobsOperations.MaxBatchPayloadBytes)
                {
                    pending = request;
                    break;
                }

                chunk.Add(request);
                chunkPayloadBytes += payloadBytes;
                offset++;
            }

            var enqueued = await EnqueueChildChunkAsync(chunk, ct);
            for (var i = 0; i < enqueued.Count; i++)
            {
                var response = enqueued[i];
                results[chunkStart + i] = response;
                if (chunk[i].IdempotencyKey is { } name)
                {
                    ChildNames[RaiseChildLatch.Name(response.JobRef.Value)] = name;
                }
            }
        }

        return results;
    }

    private async Task<IReadOnlyList<EnqueueJobResponse>> EnqueueChildChunkAsync(List<EnqueueJobRequest> chunk, CancellationToken ct) =>
        (await FencedAsync(() => jobOperations.EnqueueJobsAsync(chunk, Fence, ct))).Jobs;

    // The name each child this attempt enqueued or found was given, by its latch's name, so a wait on it names it. A replay
    // enqueues or finds its children again before it waits; a child carried over in a variable has no entry and is named by
    // its ref. Allocated lazily because most jobs never enqueue children.
    private ConcurrentDictionary<string, string>? _childNames;

    private ConcurrentDictionary<string, string> ChildNames =>
        LazyInitializer.EnsureInitialized(ref _childNames, static () => new(StringComparer.Ordinal));

    private async Task<EnqueueJobResponse> RememberChildAsync(Task<EnqueueJobResponse> enqueue, string? name)
    {
        EnqueueJobResponse child;
        try
        {
            child = await enqueue;
        }
        // A retired definition, and a suspended tenant the child names, refuse the start before it looks for the child
        // already there, and a replay starts its children again: the child this job started before the refusal began is
        // answered as it was then.
        catch (EnqueueRejectedException ex)
            when (name is not null && ex.Reason is EnqueueRejectionReason.DefinitionRetired or EnqueueRejectionReason.TenantSuspended)
        {
            if ((await ListChildJobsByNameCoreAsync([name], CancellationToken))?.GetValueOrDefault(name) is not { } found)
            {
                throw;
            }
            return found;
        }
        if (name is not null)
        {
            ChildNames[RaiseChildLatch.Name(child.JobRef.Value)] = name;
        }
        return child;
    }

    private protected override async Task<IReadOnlyDictionary<string, SignalCheckpointState>?> ListSetChildLatchesCoreAsync(
        IReadOnlyList<string> latchNames,
        CancellationToken ct
    )
    {
        var listed = await FencedAsync(() => executionStore.ListJobChildLatchesAsync(Fence, latchNames, ct));
        if (listed.Latches.Count == 0)
        {
            return null;
        }

        var map = new Dictionary<string, SignalCheckpointState>(listed.Latches.Count, StringComparer.Ordinal);
        for (var i = 0; i < listed.Latches.Count; i++)
        {
            var item = listed.Latches[i];
            map[item.CheckpointName] = new SignalCheckpointState(item.ValueFormatId, item.Value);
        }
        return map;
    }

    private protected override async Task<IReadOnlyDictionary<string, EnqueueJobResponse>?> ListChildJobsByNameCoreAsync(
        IReadOnlyList<string> names,
        CancellationToken ct
    )
    {
        var children = new Dictionary<string, EnqueueJobResponse>(StringComparer.Ordinal);
        foreach (var child in (await executionStore.ListChildJobsByNameAsync(JobId, names, ct)).Children)
        {
            children[child.IdempotencyKey] = new EnqueueJobResponse(child.JobId, child.JobRef, EnqueueJobAction.Deduplicated);
            ChildNames[RaiseChildLatch.Name(child.JobRef.Value)] = child.IdempotencyKey;
        }
        return children;
    }

    private SignalSuspendSignal ChildPending(string latchName) =>
        _childNames is not null && _childNames.TryGetValue(latchName, out var name)
            ? new SignalSuspendSignal(latchName, $"Child '{name}' pending.", name)
            : new SignalSuspendSignal(latchName, $"Child {JobRef.Prefix}{latchName[RaiseChildLatch.NamePrefix.Length..]} pending.");

    private protected override Task<(bool Stored, TResult? Value)> ReadChildResultCoreAsync<TResult>(
        JobLookup child,
        long? executionNumber,
        CancellationToken ct
    )
        where TResult : default => jobOperations.ReadResultAsync<TResult>(child, executionNumber, ct);

    private protected override async Task<(JobOutcome<TResult>? Success, string? JobName)> ReadChildSuccessCoreAsync<TResult>(
        EnqueueJobResponse child,
        long? executionNumber,
        CancellationToken ct
    )
    {
        if (child.JobId == 0)
        {
            throw new InvalidOperationException(
                $"Child job {child.JobRef.Bare} finished, but its row is gone and the result cannot be read."
            );
        }
        var (success, now) = await jobOperations.ReadSuccessAsync<TResult>(child.JobId, child.JobRef, executionNumber, ct);
        return (success, now?.JobName);
    }

    private protected override Task<IReadOnlyDictionary<long, TResult>> ReadChildResultsCoreAsync<TResult>(
        IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
        CancellationToken ct
    ) => jobOperations.ListJobResultsAsync<TResult>(executions, ct);
}
