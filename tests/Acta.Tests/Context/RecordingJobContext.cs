namespace Acta.Tests.Context;

/// <summary>
/// In-memory JobContext double for the Map and WaitChildren sugar and for step overload tests: records
/// the order of child starts and child waits, hands every start a fresh sequential id, and resolves
/// each wait from a seeded per-child-name status (defaulting to Succeeded); also records every step
/// invocation's at-most-once flag and runs its body inline. No database, no
/// substrate; only the child-job, step, variable and lock sinks are implemented, the rest throw.
/// </summary>
internal class RecordingJobContext(IReadOnlyDictionary<string, JobStatus>? seeded = null) : JobContext
{
    private readonly Dictionary<string, string> _latchToName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, object> _variables = new(StringComparer.Ordinal);
    private long _nextId;

    /// <summary>Ordered log of substrate calls: <c>start:{childName}</c> then <c>wait:{childName}</c>.</summary>
    public List<string> Events { get; } = [];

    /// <summary>Child names in start order, with the typed input each was started from.</summary>
    public List<(string Name, object Input)> Started { get; } = [];

    /// <summary>Typed child enqueue options in start order.</summary>
    public List<JobEnqueueOptions> StartOptions { get; } = [];

    /// <summary>Raw child enqueue requests in start order.</summary>
    public List<EnqueueJobRequest> RawStarted { get; } = [];

    /// <summary>Steps invoked, in order: name and the at-most-once flag each call forwarded.</summary>
    public List<(string Name, bool AtMostOnce)> Steps { get; } = [];

    /// <summary>Seeded value <see cref="ReadChildResultCoreAsync{TResult}"/> returns, when it matches <c>TResult</c>.</summary>
    public object? SeededChildResult { get; set; }

    /// <summary>The lookup each child result read handed down, in order.</summary>
    public List<JobLookup> ChildResultReads { get; } = [];

    /// <summary>The execution a child's latch names, by the child's name; none names no execution, as a latch written before the field did.</summary>
    public Func<string, long?>? LatchExecution { get; init; }

    /// <summary>Alerts raised through <c>AlertAsync</c>, in order.</summary>
    public List<(AlertSeverity Severity, string Title, string Message, string? ChannelName, string? DeduplicationKey)> Alerts { get; } = [];

    public Exception? LockReleaseException { get; init; }
    public int LockReleaseCalls { get; private set; }

    /// <summary>The locks taken so far, which is also the last one's fencing token.</summary>
    public long LockAcquires { get; private set; }

    /// <summary>Whether any release was handed a token that can cancel it.</summary>
    public bool LockReleaseCancellable { get; private set; }
    public List<Exception> LockReleaseFailures { get; } = [];

    /// <summary>The attempt's source, which a lock acquire cancels when <see cref="AcquireStopsAttempt"/> is set.</summary>
    public CancellationTokenSource? Attempt { get; init; }

    /// <summary>Whether a lock acquire answers with a hold and stops the attempt, as one answered too late does.</summary>
    public bool AcquireStopsAttempt { get; init; }

    /// <summary>What <see cref="JobContext.IsLastAttempt"/> answers.</summary>
    public bool LastAttempt { get; init; }

    public override bool IsLastAttempt => LastAttempt;

    /// <summary>Marks <paramref name="control"/> as thrown by a call on this context, as its verbs do.</summary>
    public TControl Own<TControl>(TControl control)
        where TControl : JobControlException => Thrown(control);

    public override long JobId => 1000;
    public override string JobNamespace => "test-ns";
    public override int NamespaceId => 1;
    public override string JobName => "parent";
    public override CancellationToken CancellationToken => Attempt?.Token ?? CancellationToken.None;

    private protected override Task<EnqueueJobResponse> EnqueueChildCoreAsync<TInput>(
        TInput input,
        JobEnqueueOptions options,
        CancellationToken ct
    )
    {
        var name = options.IdempotencyKey ?? throw new InvalidOperationException("child options carried no idempotency key.");
        Started.Add((name, input));
        StartOptions.Add(options);
        return Task.FromResult(Start(name));
    }

    /// <summary>A fresh child under <paramref name="name"/>, whose latch a wait finds it by.</summary>
    private EnqueueJobResponse Start(string name)
    {
        var child = new EnqueueJobResponse(++_nextId, JobRef.New(), EnqueueJobAction.Inserted);
        _latchToName[RaiseChildLatch.Name(child.JobRef.Value)] = name;
        Events.Add($"start:{name}");
        return child;
    }

    private protected override Task<EnqueueJobResponse> EnqueueChildCallCoreAsync<TInput>(
        JobRoute route,
        TInput input,
        JobEnqueueOptions options,
        CancellationToken ct
    )
    {
        Events.Add($"call:{route.Namespace}/{route.JobName}");
        return EnqueueChildCoreAsync(input, options, ct);
    }

    private protected override Task<SignalCheckpointState> WaitSignalCoreAsync(string name, CancellationToken ct)
    {
        if (!name.StartsWith(RaiseChildLatch.NamePrefix, StringComparison.Ordinal))
        {
            // A plain user signal: resolve it as immediately Set with no payload. Only the child-latch
            // shape carries an outcome envelope, and only that shape is seeded.
            Events.Add($"wait:{name}");
            return Task.FromResult(new SignalCheckpointState(0, null));
        }

        var childName = _latchToName[name];
        Events.Add($"wait:{childName}");

        var status = seeded is not null && seeded.TryGetValue(childName, out var s) ? s : JobStatus.Succeeded;
        return Task.FromResult(new SignalCheckpointState(0, ChildOutcomeEnvelope.Write(status, LatchExecution?.Invoke(childName))));
    }

    private static T Unsupported<T>() =>
        throw new NotSupportedException("RecordingJobContext only implements the child-job and step sinks.");

    private protected override Task SetProgressCoreAsync<T>(T value, CancellationToken ct) => Unsupported<Task>();

    private protected override Task SetVariableCoreAsync<T>(string name, T value, CancellationToken ct)
    {
        _variables[name] = value ?? throw new ArgumentNullException(nameof(value));
        return Task.CompletedTask;
    }

    private protected override Task SetVariableCoreAsync(string name, JobPayload payload, CancellationToken ct) => Unsupported<Task>();

    private protected override Task<(bool Found, T? Value)> TryGetVariableCoreAsync<T>(string name, CancellationToken ct)
        where T : default
    {
        var found = _variables.TryGetValue(name, out var value);
        return Task.FromResult((found, found ? (T)value! : default));
    }

    private protected override async Task<T> GetOrSetVariableCoreAsync<T>(string name, Func<Task<T>> valueFactory, CancellationToken ct)
    {
        if (!_variables.TryGetValue(name, out var stored))
        {
            stored = await valueFactory();
            _variables[name] = stored;
        }
        return (T)stored;
    }

    private protected override Task<bool> ExistsVariableCoreAsync(string name, CancellationToken ct) =>
        Task.FromResult(_variables.ContainsKey(name));

    private protected override Task<bool> DeleteVariableCoreAsync(string name, CancellationToken ct) =>
        Task.FromResult(_variables.Remove(name));

    private protected override Task ResetStateCoreAsync(CancellationToken ct) => Unsupported<Task>();

    private protected override Task SleepCoreAsync(
        string name,
        TimeSpan? delay,
        DateTime? resumeAtUtc,
        string? reason,
        CancellationToken ct
    ) => Unsupported<Task>();

    private protected override T? DeserializeSignalPayload<T>(byte valueFormatId, byte[] value)
        where T : default => Unsupported<T?>();

    private protected override Task<EnqueueJobResponse> EnqueueChildCoreAsync(EnqueueJobRequest request, CancellationToken ct)
    {
        var name = request.IdempotencyKey ?? throw new InvalidOperationException("child request carried no idempotency key.");
        RawStarted.Add(request);
        return Task.FromResult(Start(name));
    }

    private protected override Task<(bool Stored, TResult? Value)> ReadChildResultCoreAsync<TResult>(
        JobLookup child,
        long? executionNumber,
        CancellationToken ct
    )
        where TResult : default
    {
        ChildResultReads.Add(child);
        return Task.FromResult(SeededChildResult is TResult typed ? (true, typed) : (false, default(TResult)));
    }

    private protected override async Task RunStepCoreAsync(
        string name,
        Func<StepContext, Task> body,
        bool atMostOnce,
        bool recordStart,
        CancellationToken ct
    )
    {
        Steps.Add((name, atMostOnce));
        await body(new StepContext(name, JobRef));
    }

    private protected override async Task<TResult> RunStepCoreAsync<TResult>(
        string name,
        Func<StepContext, Task<TResult>> body,
        bool atMostOnce,
        bool recordStart,
        CancellationToken ct
    )
    {
        Steps.Add((name, atMostOnce));
        return await body(new StepContext(name, JobRef));
    }

    private protected override async Task<TResult> RunDbStepCoreAsync<TResult>(
        string name,
        Func<DbStepContext, Task<TResult>> body,
        bool storeResult,
        CancellationToken ct
    )
    {
        Steps.Add((name, false));
        return await body(new DbStepContext(JobId, static () => throw new NotSupportedException()).For(new StepContext(name, JobRef)));
    }

    private protected override Task<(Guid HoldToken, long FencingToken)?> AcquireLockCoreAsync(string key, CancellationToken ct)
    {
        if (AcquireStopsAttempt)
        {
            Attempt?.Cancel();
        }
        return Task.FromResult<(Guid, long)?>((Guid.NewGuid(), ++LockAcquires));
    }

    private protected override Task ReleaseLockCoreAsync(string key, Guid holdToken, CancellationToken ct)
    {
        LockReleaseCalls++;
        LockReleaseCancellable |= ct.CanBeCanceled;
        return LockReleaseException is null ? Task.CompletedTask : Task.FromException(LockReleaseException);
    }

    private protected override void OnLockReleaseFailure(string key, Exception exception) => LockReleaseFailures.Add(exception);

    private protected override Task WriteNoteCoreAsync<T>(string message, T? detail, CancellationToken ct)
        where T : default => Unsupported<Task>();

    private protected override Task<AlertRef> RaiseAlertCoreAsync(
        AlertKind kindCode,
        AlertSeverity severityCode,
        string title,
        string message,
        string? channelName,
        string? deduplicationKey,
        CancellationToken ct
    )
    {
        Alerts.Add((severityCode, title, message, channelName, deduplicationKey));
        return Task.FromResult(AlertRef.New());
    }

    private protected override Task<bool> ResolveAlertCoreAsync(string deduplicationKey, string? reasonMessage, CancellationToken ct) =>
        Unsupported<Task<bool>>();
}
