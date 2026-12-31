using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Acta;

/// <summary>
/// Per-attempt <see cref="JobContext"/> supplied to handlers. Inspection fields come from the
/// claimed row; progress, variable, and sleep operations delegate to the per-routine slice handlers. Every durable
/// write a handler makes through it carries the attempt's <see cref="ExecutionFence"/>.
/// </summary>
internal sealed partial class RuntimeJobContext(
    ClaimedJob job,
    string jobName,
    string namespaceName,
    int namespaceId,
    int leaseTtlSeconds,
    JobsOperations jobOperations,
    SignalsOperations signals,
    AlertsOperations alerts,
    ExecutionOperations executionStore,
    IJobPayloadSerializerRegistry serializers,
    LocksOperations locks,
    FiringEnvelope? firing,
    DateTime? deadlineAtUtc,
    CancellationToken ct,
    int maxInlinePayloadBytes = int.MaxValue,
    InFlightJob? inFlightJob = null,
    JobDescriptor? descriptor = null,
    ILogger? log = null,
    ActaMetrics? metrics = null,
    string? tenantName = null,
    int workerId = 0,
    Acta.IActaClock? clock = null,
    // InFlightJob.LeaseRunway for an attempt whose entry has a lease source; null for one without.
    TimeSpan? leaseRunway = null,
    NonRetryableExceptions? nonRetryableExceptions = null
) : JobContext
{
    private readonly JobDescriptor? _descriptor = descriptor;
    private readonly ILogger _log = log ?? NullLogger.Instance;
    private readonly NonRetryableExceptions _nonRetryableExceptions = nonRetryableExceptions ?? new([]);
    private int _fenced;

    /// <summary>
    /// Whether this attempt's cancellation was the execution-timeout firing rather than an external
    /// cancel, read by <see cref="HandlerInvocation"/> to record the timeout reason, which the retry budget then applies to.
    /// </summary>
    internal bool AttemptTimedOut => inFlightJob?.TimedOut ?? false;

    /// <summary>The attempt's services, from which a step's contexts are made; null where no executor built the context.</summary>
    internal IServiceProvider? AttemptServices { get; init; }

    /// <summary>
    /// Whether a write found the job no longer held by this attempt. It never clears, and the executor writes no
    /// completion for a fenced attempt, however its handler ended.
    /// </summary>
    internal bool Fenced => Volatile.Read(ref _fenced) == 1;

    private (int Attempted, int DelaySeconds, bool InBudget)? _failureRetry;
    private bool _failureRetryComputed;

    /// <summary>
    /// The retry a retryable failure of this attempt earns, planned lazily on first read so <see cref="IsLastAttempt"/>
    /// and a retryable failure share the same jittered backoff while succeeded attempts skip backoff math altogether.
    /// </summary>
    internal (int Attempted, int DelaySeconds, bool InBudget)? FailureRetry
    {
        get
        {
            if (!_failureRetryComputed)
            {
                _failureRetry = _descriptor is null ? null : WorkerFinalizer.PlanFailureRetry(_descriptor, job);
                _failureRetryComputed = true;
            }
            return _failureRetry;
        }
    }

    public override bool IsLastAttempt =>
        _descriptor is { } d && FailureRetry is { } retry && WorkerFinalizer.FailureEndsJob(d, retry, TimeUntilDeadline);

    private protected override bool IsFenced => Fenced;

    private protected override string? CorrelationKey => job.CorrelationKey;

    private protected override bool IsNonRetryable(Exception exception) =>
        _nonRetryableExceptions.Matches(exception, JobName, CancellationToken.IsCancellationRequested);

    private CancellationToken HardStopToken => inFlightJob?.HostToken ?? CancellationToken.None;

    private ExecutionFence Fence => new(JobId, ExecutionNumber, WorkerId);

    /// <summary>
    /// Sends one handler-originated write, which carries <see cref="Fence"/>. A refusal marks the attempt fenced and
    /// cancels its token, and every write after it is refused here without reaching the database.
    /// </summary>
    private async Task<T> FencedAsync<T>(Func<Task<T>> write)
    {
        if (Fenced)
        {
            throw new ExecutionFencedException($"Job {JobId} attempt {ExecutionNumber} was already fenced out; the write was not sent.");
        }

        try
        {
            return await write();
        }
        catch (ExecutionFencedException)
        {
            Interlocked.Exchange(ref _fenced, 1);
            inFlightJob?.Cancel();
            throw;
        }
    }

    private async Task FencedAsync(Func<Task> write) =>
        await FencedAsync(async () =>
        {
            await write();
            return true;
        });

    public override long JobId { get; } = job.JobId;
    public override string JobNamespace { get; } = namespaceName;
    public override int NamespaceId => namespaceId;
    public override int? TenantId { get; } = job.TenantId;
    public override string? TenantName { get; } = tenantName;
    public override string JobName { get; } = jobName;
    public override JobRef JobRef { get; } = job.JobRef;
    public override long ExecutionNumber { get; } = job.ExecutionNumber;
    public override int FailureCount => job.FailureCount;
    public override int WorkerId { get; } = workerId;
    public override CancellationToken CancellationToken { get; } = ct;
    public override IReadOnlyList<TriggeringSchedule> TriggeringSchedules { get; } = firing?.Contributors ?? [];
    public override Guid? FiringId { get; } = firing?.FiringId;
    public override DateTime CreatedAtUtc => job.CreatedAtUtc;
    public override DateTime? DeadlineAtUtc { get; } = deadlineAtUtc;

    private readonly long _claimedAt = inFlightJob?.ClaimedAtTimestamp ?? Stopwatch.GetTimestamp();

    /// <summary>
    /// The database's clock, which stamped the creation a deadline counts from: its instant at the claim plus the time
    /// run since, so a host whose clock is wrong or moves judges a deadline as every other host does.
    /// </summary>
    private protected override DateTime DeadlineNowUtc =>
        job.ClaimedAtUtc is { } claimedAtUtc ? claimedAtUtc + Stopwatch.GetElapsedTime(_claimedAt) : base.DeadlineNowUtc;

    private protected override Task SetProgressCoreAsync<T>(T value, CancellationToken ct)
    {
        var payload = JsonSerializer().Serialize(value);
        RejectJsonNull(payload, "Progress", nameof(value));
        EnsureInlineSize("progress", payload);
        return FencedAsync(() =>
            CheckpointAccess.SetAsync(executionStore, Fence, CheckpointKind.Progress, ProgressCheckpointName, payload, ct)
        );
    }

    private protected override Task SetVariableCoreAsync<T>(string name, T value, CancellationToken ct)
    {
        var payload = JsonSerializer().Serialize(value);
        if (payload.IsJsonNull)
        {
            // A value whose JSON is null removes the variable, as a null value does.
            return DeleteVariableCoreAsync(name, ct);
        }

        EnsureInlineSize($"variable '{name}'", payload);
        return FencedAsync(() => CheckpointAccess.SetAsync(executionStore, Fence, CheckpointKind.Variable, name, payload, ct));
    }

    private protected override Task SetVariableCoreAsync(string name, JobPayload payload, CancellationToken ct)
    {
        ValidatePayloadFormat(payload);
        RejectJsonNull(payload, "Variable payload", nameof(payload));
        EnsureInlineSize($"variable '{name}'", payload);
        return FencedAsync(() => CheckpointAccess.SetAsync(executionStore, Fence, CheckpointKind.Variable, name, payload, ct));
    }

    private protected override async Task<(bool Found, T? Value)> TryGetVariableCoreAsync<T>(string name, CancellationToken ct)
        where T : default
    {
        var value = await CheckpointAccess.GetAsync(executionStore, Fence, CheckpointKind.Variable, name, ct);
        return value is null ? (false, default) : (true, Deserialize<T>(value));
    }

    [DebuggerDisableUserUnhandledExceptions]
    private protected override async Task<T> GetOrSetVariableCoreAsync<T>(string name, Func<Task<T>> valueFactory, CancellationToken ct)
    {
        var existing = await CheckpointAccess.GetAsync(executionStore, Fence, CheckpointKind.Variable, name, ct);
        if (existing is not null)
        {
            return Deserialize<T>(existing);
        }

        if (JsonRefusal<T>() is { } refusal)
        {
            throw new NotSupportedException($"Job {JobRef.Bare} ('{JobName}'): the factory of variable '{name}' was not run: {refusal}.");
        }

        var value = await valueFactory();
        if (UnknownCommit is { } lost)
        {
            // As for a step's body: a value stored now would hide a step in the factory whose commit did not land.
            throw new OutcomeUnknownException(lost.Message, lost);
        }

        var payload = value is null ? JobPayload.None : JsonSerializer().Serialize(value);
        if (payload.IsNone || payload.IsJsonNull)
        {
            throw new InvalidOperationException(
                $"Job {JobRef.Bare} ('{JobName}'): the factory of variable '{name}' returned null, and null stores nothing. To "
                    + "record that work ran and returned nothing, run it as a step: a step whose body returns null is "
                    + "recorded as done with no result."
            );
        }

        EnsureInlineSize($"variable '{name}'", payload);
        // The factory has returned, so its value is a fact, as a returned step body is: an attempt-level cancel
        // must not lose it, while a hard host stop still bounds shutdown. The fence still refuses a superseded attempt.
        var stored = await FencedAsync(() =>
            CheckpointAccess.GetOrSetAsync(executionStore, Fence, CheckpointKind.Variable, name, payload, HardStopToken)
        );
        return Deserialize<T>(stored);
    }

    /// <summary>
    /// One deadline for a whole group wait, stored under a reserved sys. checkpoint name so it can never
    /// collide with a user variable. Written once and read forever after: the get-or-set upsert
    /// returns whatever landed first, so a replay, a crash, or a second call with a different
    /// timeout all resolve to the same instant and the group's budget can never restart.
    /// </summary>
    private protected override async Task<DateTime> GetOrSetWaitDeadlineCoreAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        // The DB clock, not the host's: the checkpoint dues this deadline is compared with are stamped by the
        // database, so measuring the group against anything else would import the worker's skew.
        var nowUtc = await Clock().GetUtcNowAsync(ct);
        var stored = await FencedAsync(() =>
            CheckpointAccess.GetOrSetAsync(
                executionStore,
                Fence,
                CheckpointKind.Variable,
                name,
                JsonJobPayloadSerializer.Default.Serialize(nowUtc + timeout),
                ct
            )
        );
        return DbParams.ToUtc(
            JsonJobPayloadSerializer.Default.Deserialize<DateTime>(JobPayload.Trusted(JobPayloadFormat.Json, stored.Value))
        );
    }

    private Acta.IActaClock Clock() =>
        clock ?? throw new InvalidOperationException("Bounded group waits need the Acta clock; this context was built without one.");

    private protected override Task<bool> ExistsVariableCoreAsync(string name, CancellationToken ct) =>
        CheckpointAccess.ExistsAsync(executionStore, Fence, CheckpointKind.Variable, name, ct);

    private protected override Task<bool> DeleteVariableCoreAsync(string name, CancellationToken ct) =>
        FencedAsync(() => CheckpointAccess.DeleteAsync(executionStore, Fence, CheckpointKind.Variable, name, ct));

    /// <summary>
    /// True once a wait or sleep has told the handler to suspend: the job then waits on the checkpoint it armed. Only ever
    /// set, so a wait that finds its signal cannot clear what a concurrent wait set.
    /// </summary>
    private volatile bool _suspending;

    private protected override async Task ResetStateCoreAsync(CancellationToken ct)
    {
        if (_suspending)
        {
            throw new InvalidOperationException(
                "ResetStateAsync ran after a wait or sleep suspended this attempt, as from a finally or catch block around "
                    + "one. It would delete the checkpoint the job waits on. Reset state as the handler's last action."
            );
        }

        var reset = await FencedAsync(() => jobOperations.ResetJobStateAsync(Fence, ct));
        InvalidatePreloadedSteps(reset.ResetCount);
    }

    private protected override async Task SleepCoreAsync(
        string name,
        TimeSpan? delay,
        DateTime? resumeAtUtc,
        string? reason,
        CancellationToken ct
    )
    {
        var delaySeconds = delay is { } d ? (int)d.TotalSeconds : (int?)null;
        var decision = await FencedAsync(() =>
            executionStore.ArmOrConsumeJobSleepTimerAsync(
                new Acta.ArmOrConsumeJobSleepTimerCommand(Fence, name, delaySeconds, resumeAtUtc),
                ct
            )
        );
        switch (decision.Outcome)
        {
            case ArmOrConsumeJobSleepTimerOutcomeCode.Continue:
                return;
            case ArmOrConsumeJobSleepTimerOutcomeCode.Suspend:
                // The host writes the stored due to jobs_state.next_run_at_utc and finalizes the attempt Suspended.
                _suspending = true;
                throw Thrown(new SuspendSignal(name, decision.DueAtUtc!.Value, reason));
            default:
                throw new InvalidOperationException(
                    $"Job {JobRef.Bare} cannot start the sleep '{name}': another sleep of this job is still pending. A sleep "
                        + "stays pending until the handler calls it again under its own name, so a handler that skips that "
                        + "call fails here; call the earlier sleep before this one."
                );
        }
    }

    private protected override Task<SignalCheckpointState> WaitSignalCoreAsync(string name, CancellationToken ct) =>
        WaitSignalCoreAsync(name, timeoutSeconds: null, ct);

    private protected override Task<SignalCheckpointState> WaitSignalCoreAsync(string name, int? timeoutSeconds, CancellationToken ct) =>
        WaitCheckpointAsync(name, timeoutSeconds, dueAtUtc: null, ct);

    private protected override Task<SignalCheckpointState> WaitSignalUntilCoreAsync(string name, DateTime dueAtUtc, CancellationToken ct) =>
        WaitCheckpointAsync(name, timeoutSeconds: null, dueAtUtc, ct);

    private async Task<SignalCheckpointState> WaitCheckpointAsync(
        string name,
        int? timeoutSeconds,
        DateTime? dueAtUtc,
        CancellationToken ct
    )
    {
        var kind = name.StartsWith(RaiseChildLatch.NamePrefix, StringComparison.Ordinal) ? CheckpointKind.Child : CheckpointKind.Signal;
        var decision = await FencedAsync(() => signals.WaitJobSignalAsync(Fence, kind, name, timeoutSeconds, dueAtUtc, ct));
        if (decision.Outcome == WaitJobSignalOutcomeCode.SuspendPending)
        {
            _suspending = true;
        }
        return decision.Outcome switch
        {
            WaitJobSignalOutcomeCode.ContinueSet => new SignalCheckpointState(decision.ValueFormatId, decision.Value),
            // The host locks the checkpoint and finalizes the attempt Suspended (or Ready if a raise won the race).
            WaitJobSignalOutcomeCode.SuspendPending => throw Thrown(
                kind == CheckpointKind.Child ? ChildPending(name) : new SignalSuspendSignal(name)
            ),
            WaitJobSignalOutcomeCode.TimedOut => new SignalCheckpointState(0, null, TimedOut: true),
            _ => throw new InvalidOperationException(
                $"wait_job_signal returned an unknown outcome for job {JobRef.Bare}, signal '{name}'."
            ),
        };
    }

    /// <summary>
    /// The wait timed out, so the child and everything under it is work nobody will read. Reason wait-timed-out, not
    /// parent-cancelled: the parent was not cancelled. Every node's cancel carries this attempt's fence, since the
    /// attempt can lose the parent after its wait expired, and a newer attempt may have restarted that child and wait
    /// on it. The walk is follow-up transactions, not atomic with the Expired flip: only the parent replaying this wait
    /// repairs a walk a crash cut short, and a parent that lands terminal without replaying strands the rest
    /// (docs/known-limitations.md).
    /// </summary>
    private protected override async Task CancelTimedOutChildCoreAsync(EnqueueJobResponse child, CancellationToken ct)
    {
        // Parentage is a safety rail, not an optimization. A wait refuses a job that is not this job's child before it
        // stores anything, but an id whose row was not there to read passes that check, and its wait can only ever
        // expire, because nothing will raise a latch nobody writes. Without the check here it would cancel whatever
        // job holds that id by now, in another namespace or tenant, irreversibly and silently. The child's own row is
        // read by key, so a sibling another transaction is still enqueuing never holds the check up.
        var stored = await jobOperations.GetAsync(child, ct);
        if (stored?.ParentJobId != JobId)
        {
            // The awaiting job and its namespace are already on the log scope, so the detail names only the
            // target. One warning, not a throw: the wait did time out, and a handler bug should be loud in
            // telemetry rather than destructive in the ledger.
            if (_log.IsEnabled(LogLevel.Warning))
            {
                ActaLog.ChildWaitCancelSkipped(_log, (stored?.JobRef ?? child.JobRef).ToString());
            }
            return;
        }

        var input = new JobControlInput(null, EventReason.WaitTimedOut, "Parent's child wait timed out.");

        // The child's own latch on this job is Expired, so no raise is needed or possible here; the walk raises
        // each descendant's latch on its parent, which it has already made terminal.
        await FencedAsync(() => jobOperations.CancelTreeAsync(stored.JobId, input, Fence, ct));
    }

    /// <summary>Read replayed children together. A missing row still has a latch on its parent.</summary>
    private protected override async ValueTask<IReadOnlyList<EnqueueJobResponse>> WithIdsAsync(IReadOnlyList<EnqueueJobResponse> children)
    {
        List<Guid>? refs = null;
        foreach (var child in children)
        {
            if (child.JobRef.Ledger is not null)
            {
                await jobOperations.Ledger.CheckAsync(child.JobRef, CancellationToken);
            }
            if (child.JobId == 0)
            {
                (refs ??= []).Add(child.JobRef.Value);
            }
            else if (
                _childNames?.ContainsKey(RaiseChildLatch.Name(child.JobRef.Value)) != true
                && await jobOperations.GetAsync(child, CancellationToken) is { } stored
            )
            {
                CheckParent(stored.ParentJobId, stored.JobRef);
            }
        }
        if (refs is null)
        {
            return children;
        }
        var rows = await jobOperations.ListJobsByRefAsync(refs.Distinct().ToArray(), CancellationToken);
        var found = rows.Jobs.ToDictionary(row => row.JobRef);
        var resolved = children.ToArray();
        for (var i = 0; i < resolved.Length; i++)
        {
            var child = resolved[i];
            if (child.JobId == 0 && found.TryGetValue(child.JobRef.Value, out var row))
            {
                CheckParent(row.ParentJobId, child.JobRef);
                resolved[i] = child with { JobId = row.JobId };
            }
        }
        return resolved;

        void CheckParent(long? parent, JobRef jobRef)
        {
            if (parent != JobId)
            {
                throw new NotSupportedException(
                    $"Job {jobRef} is not a child of this job, and only a child tells its parent that it finished. "
                        + "Enqueue it with EnqueueChildAsync to wait on it."
                );
            }
        }
    }

    private protected override T? DeserializeSignalPayload<T>(byte valueFormatId, byte[] value)
        where T : default
    {
        var serializer = serializers.Resolve(valueFormatId);
        var payload = JobPayload.Trusted(serializer.Format, value);
        return serializer.Deserialize<T>(payload);
    }

    private protected override Task WriteNoteCoreAsync<T>(string message, T? detail, CancellationToken ct)
        where T : default
    {
        JobPayload? payload = null;
        if (detail is not null)
        {
            var serialized = JsonSerializer().Serialize(detail);
            EnsureInlineSize("note detail", serialized);
            payload = serialized;
        }

        // Truncated rather than rejected: the message is prose for a human reading the timeline, and
        // failing a handler's note because its sentence ran long would be a poor trade. The detail
        // payload is the part that hard-throws.
        return FencedAsync(() => executionStore.RecordJobNoteAsync(Fence, message.Truncate(ActaTextLimits.EventMessage)!, payload, ct));
    }

    private protected override async Task<AlertRef> RaiseAlertCoreAsync(
        AlertKind kindCode,
        AlertSeverity severityCode,
        string title,
        string message,
        string? channelName,
        string? deduplicationKey,
        CancellationToken ct
    ) =>
        new(
            (
                await FencedAsync(() =>
                    alerts.RaiseAlertAsync(
                        RaiseAlertCommand.Direct(
                            JobNamespace,
                            JobId,
                            kindCode,
                            severityCode,
                            title,
                            message,
                            channelName,
                            deduplicationKey,
                            Fence
                        ),
                        ct
                    )
                )
            ).AlertRef,
            JobRef.Ledger
        );

    /// <summary>The job's own handler resolves it, so the job's ref is the actor, as for a reset of its state.</summary>
    private protected override Task<bool> ResolveAlertCoreAsync(string deduplicationKey, string? reasonMessage, CancellationToken ct) =>
        FencedAsync(async () =>
            await alerts.GetAlertRefByDeduplicationKeyAsync(NamespaceId, deduplicationKey, ct) is { } open
            && (await alerts.As(JobRef.Bare.ToString()).ResolveAlertAsync(open, reasonMessage, Fence, ct)).Action == ControlAction.Applied
        );

    /// <summary>
    /// A write the handler sends (a variable, progress, a note's detail) throws past the inline cap and never reaches
    /// storage.
    /// </summary>
    private void EnsureInlineSize(string entryPoint, JobPayload payload)
    {
        var length = payload.Data.Length;
        if (length > maxInlinePayloadBytes)
        {
            throw new PayloadTooLargeException(entryPoint, length, maxInlinePayloadBytes);
        }
    }

    /// <summary>
    /// The application's serializer for the format, except that a sys. job's JSON is Acta's own: peers and the retention
    /// sweep read it too, so no application's JSON options shape it.
    /// </summary>
    private IJobPayloadSerializer Serializer(byte formatId) =>
        formatId == JobPayloadFormat.Json.Id && NameSyntax.StartsWithSystemPrefix(JobName)
            ? JsonJobPayloadSerializer.Default
            : serializers.Resolve(formatId);

    private IJobPayloadSerializer JsonSerializer() => Serializer(JobPayloadFormat.Json.Id);

    /// <summary>
    /// Why the JSON serializer has no metadata for <typeparamref name="T"/>, as for a type the context of a reflection-free
    /// host lacks, or null: asked before the work that makes a value, which would take effect and lose it. Only Acta's own
    /// JSON serializer can be asked; one the host registered is trusted.
    /// </summary>
    private string? JsonRefusal<T>()
    {
        if (!serializers.IsRegistered(JobPayloadFormat.Json.Id) || JsonSerializer() is not JsonJobPayloadSerializer json)
        {
            return null;
        }

        try
        {
            return json.Options.TryGetTypeInfo(typeof(T), out _)
                ? null
                : $"the JSON serializer has no metadata for '{typeof(T).FullName}'. Add the type to the JsonSerializerContext the "
                    + "host registers with UseJsonPayloads";
        }
        catch (Exception)
        {
            // Metadata that cannot be built, as for a type with two properties of one JSON name, is the serializer's to report
            // when it is given a value: a body that returns none is not refused for it.
            return null;
        }
    }

    private T Deserialize<T>(CheckpointValue row)
    {
        var serializer = Serializer(row.ValueFormatId);
        var payload = JobPayload.Trusted(serializer.Format, row.Value);
        return serializer.Deserialize<T>(payload);
    }

    private void ValidatePayloadFormat(JobPayload payload)
    {
        if (payload.IsNone)
        {
            throw new ArgumentException("Variable payload cannot be None.", nameof(payload));
        }
        // Throws for a format no serializer is registered for, naming the registration call.
        _ = serializers.Resolve(payload.Format.Id);
    }

    /// <summary>Refuses a JSON null where a value is required: a raw variable payload and progress.</summary>
    private static void RejectJsonNull(JobPayload payload, string subject, string paramName)
    {
        if (payload.IsJsonNull)
        {
            throw new ArgumentException($"{subject} cannot be a top-level JSON null.", paramName);
        }
    }
}

/// <summary>
/// The one generic CRUD operation over a <c>checkpoints</c> row (user variables and the progress
/// checkpoint): last-writer-wins set, get, atomic get-or-set, exists, and delete, dispatched by
/// <see cref="AccessJobCheckpointAction"/> through <see cref="ExecutionOperations.AccessJobCheckpointAsync"/>. Checkpoint
/// kinds with their own concurrency choreography (signals, timers, child latches) keep dedicated
/// operations; plain CRUD shares this one shape. Caller owns name validation, kind selection,
/// and typed serialization; this op owns the durable row shape. Set, get-or-set, and delete land only under the fence.
/// </summary>
internal static class CheckpointAccess
{
    public static Task SetAsync(
        ExecutionOperations store,
        ExecutionFence fence,
        CheckpointKind kind,
        string name,
        JobPayload payload,
        CancellationToken ct
    )
    {
        EnsureWritable(payload);
        return Run(store, AccessJobCheckpointAction.Set, fence, kind, name, payload, ct);
    }

    public static async Task<CheckpointValue?> GetAsync(
        ExecutionOperations store,
        ExecutionFence fence,
        CheckpointKind kind,
        string name,
        CancellationToken ct
    )
    {
        var row = await Run(store, AccessJobCheckpointAction.Get, fence, kind, name, null, ct);
        return row.Found == 0 ? null : ToValue(row);
    }

    public static async Task<CheckpointValue> GetOrSetAsync(
        ExecutionOperations store,
        ExecutionFence fence,
        CheckpointKind kind,
        string name,
        JobPayload payload,
        CancellationToken ct
    )
    {
        EnsureWritable(payload);
        var row = await Run(store, AccessJobCheckpointAction.GetOrSet, fence, kind, name, payload, ct);
        return row.Found == 0
            ? throw new InvalidOperationException("access_job_checkpoint get-or-set returned no stored value.")
            : ToValue(row);
    }

    public static async Task<bool> ExistsAsync(
        ExecutionOperations store,
        ExecutionFence fence,
        CheckpointKind kind,
        string name,
        CancellationToken ct
    ) => (await Run(store, AccessJobCheckpointAction.Exists, fence, kind, name, null, ct)).Found != 0;

    public static async Task<bool> DeleteAsync(
        ExecutionOperations store,
        ExecutionFence fence,
        CheckpointKind kind,
        string name,
        CancellationToken ct
    ) => (await Run(store, AccessJobCheckpointAction.Delete, fence, kind, name, null, ct)).Found != 0;

    // A variable value must carry a real payload: a non-None format with a non-zero id.
    private static void EnsureWritable(JobPayload payload)
    {
        if (payload.IsNone)
        {
            throw new ArgumentException("Variable payload cannot be None.", nameof(payload));
        }
    }

    private static Task<AccessJobCheckpointResponse> Run(
        ExecutionOperations store,
        AccessJobCheckpointAction action,
        ExecutionFence fence,
        CheckpointKind kind,
        string name,
        JobPayload? payload,
        CancellationToken ct
    ) =>
        store.AccessJobCheckpointAsync(
            new AccessJobCheckpointCommand(action, fence, kind, name, payload?.Format.Id ?? 0, payload?.Data.ToArray()),
            ct
        );

    private static CheckpointValue ToValue(AccessJobCheckpointResponse row)
    {
        return row.ValueFormatId is not { } format || row.Value is not { } value || row.Version is not { } version
            ? throw new InvalidOperationException("access_job_checkpoint returned a found checkpoint with NULL value columns.")
            : new CheckpointValue(format, value, version);
    }
}
