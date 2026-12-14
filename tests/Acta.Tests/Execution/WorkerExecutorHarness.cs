using Acta.Tests.Conformance.Testing;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Execution;

/// <summary>
/// Drives one real attempt end to end through <see cref="WorkerExecutor.ExecuteAsync"/> and
/// <see cref="WorkerFinalizer.FinalizeAsync"/> over the real execution and lock groups on scripted sessions: the
/// start CAS, a handler that runs one durable step, and the completion CAS. The script says what
/// <c>record_job_step</c> and <c>complete_executions</c> answer, and the harness
/// keeps every <see cref="BoundCompletion"/> the runner bound plus the subset the scripted CAS applied, so
/// a test can assert on the completion shape rather than on a database. Reusable for executor unit tests;
/// add scripted knobs here, not per test.
/// </summary>
internal sealed class WorkerExecutorHarness(
    RecordJobStepOutcomeCode stepOutcome = RecordJobStepOutcomeCode.Succeeded,
    CompleteExecutionsAction completionAction = CompleteExecutionsAction.Completed,
    bool cancelAttemptOnStepCompletion = false,
    int maxAttempts = 3,
    int failureCount = 0,
    int? maxInlinePayloadBytes = null,
    string? concurrencyKey = null,
    int? concurrencyLimit = null,
    bool slotGranted = true,
    int slotRacesLost = 0,
    string? rateLimit = null,
    string? rateName = null,
    DateTime? rateResumeAtUtc = null,
    int? rateWaitMilliseconds = null,
    bool cancelAttemptDuringRateWait = false,
    bool cancelWorkerDuringRateWait = false,
    DateTime? deadlineAtUtc = null,
    bool slotThrows = false,
    bool rateThrows = false,
    bool scopeDisposalThrows = false,
    TimeSpan scopeDisposalTime = default,
    string? backoff = null,
    bool inputDeserializationThrows = false,
    string jobName = "harness-job",
    JobStatusCode unmatchedRowStatus = JobStatusCode.Executing,
    byte[]? replayedStepResult = null,
    Type[]? doNotRetry = null,
    JobKindCode jobKind = JobKindCode.Ordinary,
    bool leaseLostOnFiringRead = false
)
{
    /// <summary>The step the default handler runs; asserted on by name in the ownership pins.</summary>
    public const string StepName = "charge-card";

    private const int WorkerId = 7;

    // The worker token the runner is handed, cancelled by the script when a fact wants a shutdown.
    private readonly CancellationTokenSource _workerCts = new();

    // The entry RunAsync runs, linked from the worker token as the claimer links it.
    private InFlightJob? _entry;

    // The registry RunAsync's entry is held in, as the claimer holds every claim.
    private InFlightJobRegistry? _registry;

    // The worker state the executor and finalizer read, held here so a fact can retire the definition mid-attempt.
    private readonly WorkerContext _context = new(new WorkerRegistration("harness", null, null, new("default", []), []));
    private readonly ScriptedExecutionStore _store = new(stepOutcome, completionAction, unmatchedRowStatus, replayedStepResult);
    private readonly ScriptedLockStore _locks = new(
        slotGranted,
        slotRacesLost,
        rateResumeAtUtc,
        rateWaitMilliseconds,
        slotThrows,
        rateThrows
    );

    private readonly RecordingLogger _log = new();

    /// <summary>Every concurrency-slot acquire the runner issued, in order.</summary>
    public IReadOnlyList<SlotRequest> SlotRequests => _locks.SlotRequests;

    /// <summary>How many held slots the runner released.</summary>
    public int SlotReleases => _locks.SlotReleases;

    /// <summary>Every rate reservation the runner asked the meter for, in order.</summary>
    public IReadOnlyList<RateRequest> RateRequests => _locks.RateRequests;

    /// <summary>Every completion the runner bound, in submission order.</summary>
    public IReadOnlyList<BoundCompletion> Submitted => _store.Submitted;

    /// <summary>Every log line the runner wrote, for the arms whose whole contract is what they say.</summary>
    public IReadOnlyList<LogEntry> Log => _log.Entries;

    /// <summary>The <see cref="System.Diagnostics.Stopwatch"/> timestamp of the scripted mid-wait attempt cancel, once it fired.</summary>
    public long? AttemptCancelledAt { get; private set; }

    /// <summary>Whether the attempt ever reached <c>start_job_step</c>, i.e. whether the handler ran at all.</summary>
    public bool HandlerRan => _store.RecordedSteps > 0;

    /// <summary>The subset whose completion CAS matched a row; a NotOwner answer writes nothing.</summary>
    public IReadOnlyList<BoundCompletion> Applied => _store.Applied;

    /// <summary>The single completion, for the pins that expect exactly one.</summary>
    public BoundCompletion Completion => Assert.Single(Submitted);

    /// <summary>How many entries the worker holds once <see cref="RunAsync"/> has ended.</summary>
    public int Held => _registry!.Count();

    /// <summary>The ref of the job the last run claimed.</summary>
    public JobRef JobRef => _entry!.Claim.JobRef;

    /// <summary>
    /// Fires the attempt's execution timeout now, so <c>InFlightJob.TimedOut</c> reads true and the linked
    /// attempt token cancels after it. Call from inside a handler; the handler must then observe its token, as a
    /// cooperative handler does in production.
    /// </summary>
    public void TimeOutAttempt() => _entry!.ArmTimeout(TimeSpan.Zero);

    /// <summary>
    /// Cancels the attempt token now, with no timeout and the worker still running, as a lost lease or a lost lock
    /// does. Call from inside a handler that then observes its token.
    /// </summary>
    public void AbortAttempt() => _entry!.Cancel();

    /// <summary>
    /// Records the claim's definition as retired, as the heartbeat does on reading the catalog. Call before a run, or
    /// from inside a handler to retire it while the attempt is in flight.
    /// </summary>
    public void RetireDefinition() => _context.ReplaceRetiredDefinitions(new Dictionary<int, int> { [1] = 3600 });

    /// <summary>
    /// Re-overlays the claim's definition with <paramref name="profile"/>, as the heartbeat does on reading a changed
    /// catalog. Call from inside a handler to change it while the attempt is in flight.
    /// </summary>
    public void OverlayAlertProfile(AlertProfileCode profile) =>
        _context.DescriptorByDefinitionId[1] = _context.DescriptorByDefinitionId[1] with { AlertProfile = profile };

    /// <summary>
    /// Runs one attempt. The default handler invokes <c>ctx.RunStepAsync</c> once with a body that
    /// succeeds, so the scripted <c>record_job_step</c> answer is what decides the outcome.
    /// </summary>
    public async Task<RunOnceStatus> RunAsync(Func<JobContext, CancellationToken, Task>? handler = null)
    {
        handler ??= static (ctx, _) => ctx.RunStepAsync(StepName, static step => Task.CompletedTask);
        _entry = new InFlightJob(Job(), leaseRunway: null, _workerCts.Token);
        _store.OnStepCompletion = cancelAttemptOnStepCompletion ? _entry.Cancel : null;
        _store.OnFiringRead = leaseLostOnFiringRead ? _entry.Cancel : null;
        _locks.OnRateRequest =
            cancelAttemptDuringRateWait ? CancelAttempt
            : cancelWorkerDuringRateWait ? _workerCts.Cancel
            : null;

        var executor = Executor(
            Descriptor(
                jobName,
                handler,
                maxAttempts,
                backoff,
                concurrencyLimit,
                rateLimit,
                rateName,
                deadlineAtUtc,
                inputDeserializationThrows
            ),
            out _registry
        );
        _registry.TryAdd(_entry);
        return await executor.RunInlineAsync(_entry, _workerCts.Token);

        void CancelAttempt()
        {
            AttemptCancelledAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _entry.Cancel();
        }
    }

    /// <summary>
    /// Runs one attempt on an executor loop whose hand-off to the finalizer is full, as it is while an earlier write
    /// repeats, and stops the worker once the handler has ended, so the loop gives up the completion it holds.
    /// </summary>
    public async Task RunAndStopAtHandOffAsync(Func<JobContext, CancellationToken, Task> handler)
    {
        var handlerEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _entry = new InFlightJob(Job(), leaseRunway: null, _workerCts.Token);
        var executor = Executor(
            Descriptor(
                jobName,
                async (ctx, token) =>
                {
                    try
                    {
                        await handler(ctx, token);
                    }
                    finally
                    {
                        handlerEnded.SetResult();
                    }
                },
                maxAttempts,
                backoff,
                concurrencyLimit,
                rateLimit,
                rateName,
                deadlineAtUtc,
                inputDeserializationThrows
            ),
            out var registry
        );

        // No finalizer reads the hand-off, so one stand-in entry queued to capacity holds it full.
        var queued = new InFlightJob(Job(), leaseRunway: null, CancellationToken.None);
        while (registry.Completed.Writer.TryWrite(queued)) { }
        registry.TryAdd(_entry);
        await registry.Claimed.Writer.WriteAsync(_entry);

        var loop = executor.RunLoopAsync(_workerCts.Token);
        await handlerEnded.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await _workerCts.CancelAsync();
        await loop.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Drives one claimed job through the real <see cref="WorkerExecutor"/> with an EMPTY descriptor
    /// index: the state a deployment that dropped the definition leaves a worker in. The scripted
    /// store is the same one, so a test reads the released claim off <see cref="Submitted"/> and the
    /// bounce off <see cref="Log"/>.
    /// </summary>
    public Task<RunOnceStatus> RunWithNoDescriptorAsync()
    {
        _entry = new InFlightJob(Job(), leaseRunway: null, CancellationToken.None);
        return Executor(descriptor: null, out _).RunInlineAsync(_entry, CancellationToken.None);
    }

    /// <summary>
    /// Drives a claim whose lease runway was spent before an executor took it, as a claim that waited out a stalled
    /// write lands: its attempt token is already cancelled, so the default handler never starts its step.
    /// </summary>
    public Task<RunOnceStatus> RunWithSpentRunwayAsync()
    {
        _entry = new InFlightJob(Job(), leaseRunway: TimeSpan.Zero, _workerCts.Token);
        var descriptor = Descriptor(
            jobName,
            static (ctx, _) => ctx.RunStepAsync(StepName, static step => Task.CompletedTask),
            maxAttempts,
            backoff,
            concurrencyLimit,
            rateLimit,
            rateName,
            deadlineAtUtc,
            inputDeserializationThrows
        );
        return Executor(descriptor, out _).RunInlineAsync(_entry, _workerCts.Token);
    }

    // The worker this runtime would be: registered for one namespace, with the descriptor the claim names, if any.
    private WorkerExecutor Executor(JobDescriptor? descriptor, out InFlightJobRegistry registry)
    {
        var context = _context;
        context.NamespaceId = 1;
        context.WorkerId = WorkerId;
        if (descriptor is not null)
        {
            context.DescriptorByDefinitionId[1] = descriptor;
        }

        // One options instance feeds the attempt context and the invocation, so a configured cap moves the
        // handler-write limit and the result warning together, as it does in a host.
        var options = new JobsOptions();
        if (maxInlinePayloadBytes is { } configuredCap)
        {
            options.Advanced.MaxInlinePayloadBytes = configuredCap;
        }

        registry = new InFlightJobRegistry(options);
        var finalizer = new WorkerFinalizer(
            _store.Execution,
            _store.Jobs,
            new WorkerWakeupPublisher(new InProcessWakeup()),
            options,
            context,
            registry,
            _log,
            metrics: null
        );
        return new WorkerExecutor(
            _locks.Locks,
            new HarnessClock(),
            new HarnessSerializers(),
            new StoreOnlyServices(_store.Execution, _store.Jobs, scopeDisposalThrows, scopeDisposalTime),
            options,
            new JobBehaviorPipeline([]),
            new NonRetryableExceptions(doNotRetry ?? []),
            context,
            registry,
            finalizer,
            _log
        );
    }

    // A deadline lands as the claim's creation plus a whole-second policy, so a fact's instant is reached through both.
    private ClaimedJob Job() =>
        ClaimTestOps.Claimed(
            jobId: 4242,
            jobRef: JobRef.New(),
            kind: jobKind,
            concurrencyKey: concurrencyKey,
            executionNumber: 3,
            failureCount: failureCount,
            createdAtUtc: deadlineAtUtc?.AddSeconds(-1) ?? DateTime.UtcNow
        );

    private static JobDescriptor Descriptor(
        string jobName,
        Func<JobContext, CancellationToken, Task> handler,
        int maxAttempts,
        string? backoff,
        int? concurrencyLimit,
        string? rateLimit,
        string? rateName,
        DateTime? deadlineAtUtc,
        bool inputDeserializationThrows
    ) =>
        new(
            JobName: jobName,
            HandlerType: typeof(WorkerExecutorHarness),
            MethodName: "N/A",
            InputType: typeof(NoInput),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.None,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Normal,
            MaxAttempts: maxAttempts,
            EventRecording: EventRecordingCode.Audit,
            AlertProfile: AlertProfileCode.OnFailure,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: async (_, _, ctx, token) =>
            {
                await handler(ctx, token);
                return new JobHandlerOutput(false, null);
            },
            DeserializeInput: (_, _) =>
                inputDeserializationThrows ? throw new FormatException("The input is not a NoInput.") : new NoInput(),
            SerializeResult: null
        )
        {
            Backoff = backoff,
            ConcurrencyLimit = concurrencyLimit,
            RateLimit = rateLimit,
            RateName = rateName,
            DeadlineSeconds = deadlineAtUtc is null ? null : 1,
        };

    // The real execution group over a scripted session. Only the calls one attempt makes are
    // answered; everything else throws so a future change that starts leaning on another call is
    // visible rather than silent.
    /// <summary>A set <c>replayedStepResult</c> is the step's stored row: it already succeeded with those JSON bytes.</summary>
    private sealed class ScriptedExecutionStore(
        RecordJobStepOutcomeCode stepOutcome,
        CompleteExecutionsAction completionAction,
        JobStatusCode unmatchedRowStatus,
        byte[]? replayedStepResult
    )
    {
        private readonly List<BoundCompletion> _submitted = [];
        private readonly List<BoundCompletion> _applied = [];
        private int _recordedSteps;
        private ServiceProvider? _services;

        public ExecutionOperations Execution => Services().GetRequiredService<ExecutionOperations>();

        /// <summary>The jobs operations over the same session: a handler cancel walks the children the store never stages.</summary>
        public JobsOperations Jobs => Services().GetRequiredService<JobsOperations>();

        public IReadOnlyList<BoundCompletion> Submitted => _submitted;
        public IReadOnlyList<BoundCompletion> Applied => _applied;

        /// <summary>How many step records the attempt sent: a harness handler's step has no start, so its record shows it ran.</summary>
        public int RecordedSteps => _recordedSteps;

        // Fires as record_job_step answers, so a test can model the heartbeat cancelling the attempt
        // token the instant the slot is proven stolen.
        public Action? OnStepCompletion { get; set; }

        // Set, the firing read never answers: it fails after this has run, so a test can model a lease lost in an outage.
        public Action? OnFiringRead { get; set; }

        private ServiceProvider Services() => _services ??= new ScriptedSession(Answer).Services();

        private object? Answer(BoundCall call) =>
            call.Stem switch
            {
                // Only an at-most-once step starts: a first start, which invokes the body.
                "StartJobStep" => new StartJobStepResponse(
                    StartJobStepOutcomeCode.Invoke,
                    Version: 1,
                    ResultFormatId: 0,
                    Result: null,
                    FailureMessage: null,
                    StartedExecutionNumber: 3
                ),
                "RecordJobStep" => RecordJobStep(),
                "CompleteExecutions" => BoundCompletion.Read(call).Select(Complete).ToList(),
                // The deadline path cancels descendants, and a harness job has none.
                "ListChildJobIds" => Array.Empty<long>(),
                "GetJobStepState" => new (GetJobStepStateStep?, long)[]
                {
                    (
                        replayedStepResult is null
                            ? null
                            : new GetJobStepStateStep(StepName, StepStatusCode.Succeeded, JobPayloadFormat.Json.Id, replayedStepResult),
                        0
                    ),
                },
                "ListJobChildLatches" => new ListJobChildLatchesItem?[] { null },
                // A permanent job's attempt reads its firing, and a harness job has none recorded.
                "GetScheduleFiring" => ReadFiring(),
                _ => throw new NotSupportedException(call.Stem),
            };

        private object? ReadFiring()
        {
            if (OnFiringRead is null)
            {
                return null;
            }

            OnFiringRead();
            throw new TimeoutException("The database did not answer.");
        }

        private RecordJobStepResponse RecordJobStep()
        {
            _recordedSteps++;
            OnStepCompletion?.Invoke();
            return new RecordJobStepResponse(stepOutcome);
        }

        private CompleteExecutionsRow Complete(BoundCompletion completion)
        {
            _submitted.Add(completion);
            if (completionAction != CompleteExecutionsAction.Completed)
            {
                // The CAS matched no row: nothing is written, and the reported status is the row's
                // current one rather than anything this attempt asked for.
                return new CompleteExecutionsRow(
                    completion.JobId,
                    completion.ExecutionNumber,
                    (CompleteExecutionsAction)completionAction,
                    (byte)unmatchedRowStatus,
                    FinalNextRunAtUtc: null,
                    DateTime.UtcNow,
                    ParentReleased: false,
                    LanePromoted: false
                );
            }

            _applied.Add(completion);
            return new CompleteExecutionsRow(
                completion.JobId,
                completion.ExecutionNumber,
                CompleteExecutionsAction.Completed,
                FinalStatus(completion),
                FinalNextRunAtUtc: null,
                DateTime.UtcNow,
                ParentReleased: false,
                LanePromoted: false
            );
        }

        // Mirrors what complete_executions lands the job in for the shapes this harness produces: a
        // re-arm goes Ready, a handler-control decision takes the requested status, and everything
        // else follows the attempt outcome.
        private static byte FinalStatus(BoundCompletion completion) =>
            completion switch
            {
                { RescheduleEventCode: not null } => (byte)JobStatusCode.Ready,
                { HandlerStatusCode: { } handler } => handler,
                { Outcome: CompletionKind.Succeeded } => (byte)JobStatusCode.Succeeded,
                { Outcome: CompletionKind.Cancelled } => (byte)JobStatusCode.Cancelled,
                _ => (byte)JobStatusCode.Failed,
            };
    }

    /// <summary>One line the runner wrote: enough to pin an arm whose whole contract is the log.</summary>
    internal sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class RecordingLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
    }

    // The services the executor resolves for an attempt, and a scope that is the provider itself: the
    // stores are the scripted ones, the signal seam and the alert sink are never reached by a handler
    // that runs one step, and anything else resolves to null.
    private sealed class StoreOnlyServices(ExecutionOperations store, JobsOperations jobs, bool disposalThrows, TimeSpan disposalTime)
        : IServiceProvider,
            IServiceScopeFactory,
            IServiceScope,
            IAsyncDisposable
    {
        private readonly WorkerWakeupPublisher _wakeup = new(new InProcessWakeup());
        private readonly JobContextAccessor _accessor = new();

        public IServiceProvider ServiceProvider => this;

        public object? GetService(Type serviceType) =>
            serviceType == typeof(ExecutionOperations) ? store
            : serviceType == typeof(JobsOperations) ? jobs
            : serviceType == typeof(IServiceScopeFactory) ? this
            : serviceType == typeof(WorkerWakeupPublisher) ? _wakeup
            : serviceType == typeof(IJobContextAccessor) ? _accessor
            : serviceType == typeof(SignalsOperations) ? ScriptedSession.Unreachable.GetRequiredService<SignalsOperations>()
            : serviceType == typeof(AlertsOperations) ? ScriptedSession.Unreachable.GetRequiredService<AlertsOperations>()
            : null;

        public IServiceScope CreateScope() => this;

        public void Dispose() { }

        // The attempt scope is this provider, so a slow or throwing disposal stands in for a scoped service that is.
        public async ValueTask DisposeAsync()
        {
            await Task.Delay(disposalTime);
            if (disposalThrows)
            {
                throw new InvalidOperationException("A scoped service threw while disposing.");
            }
        }
    }

    private sealed class HarnessClock : IActaClock
    {
        public ValueTask<DateTime> GetUtcNowAsync(CancellationToken ct) => ValueTask.FromResult(DateTime.UnixEpoch);
    }

    // The attempt itself carries no payload, but a handler can write a variable or progress value, and
    // those go through the real JSON serializer so the inline-size cap is reached the way production
    // reaches it. Every other format still throws, keeping an accidental dependency visible.
    private sealed class HarnessSerializers : IJobPayloadSerializerRegistry
    {
        public IJobPayloadSerializer Resolve(byte formatId) =>
            formatId == JobPayloadFormat.Json.Id ? JsonJobPayloadSerializer.Default : throw new NotSupportedException();

        public bool IsRegistered(byte formatId) => formatId == JobPayloadFormat.Json.Id;
    }

    // The one exception class the retry helper repeats and admission bounces on: a provider fault, not
    // a handler fault.
    private sealed class ProviderDown() : System.Data.Common.DbException("connection dropped");

    /// <summary>
    /// Scripted admission: the real lock group over a session that answers the slot acquire and the rate
    /// reservation the way the script says, records what the runner asked for, and counts releases; any
    /// other lock call, the handler-facing acquire among them, throws, so an attempt that starts using it
    /// is visible rather than silent.
    /// </summary>
    private sealed class ScriptedLockStore(
        bool slotGranted,
        int slotRacesLost,
        DateTime? rateResumeAtUtc,
        int? rateWaitMilliseconds,
        bool slotThrows,
        bool rateThrows
    )
    {
        private readonly List<SlotRequest> _slotRequests = [];
        private readonly List<RateRequest> _rateRequests = [];
        private LocksOperations? _locks;

        public LocksOperations Locks => _locks ??= new ScriptedSession(Answer).Services().GetRequiredService<LocksOperations>();

        public IReadOnlyList<SlotRequest> SlotRequests => _slotRequests;

        public IReadOnlyList<RateRequest> RateRequests => _rateRequests;

        /// <summary>Runs after the first reservation is recorded: the script's way to cancel the attempt mid-wait.</summary>
        public Action? OnRateRequest { get; set; }

        public int SlotReleases { get; private set; }

        private object? Answer(BoundCall call) =>
            call.Stem switch
            {
                "AcquireLockSlot" => AcquireLockSlot(
                    new SlotRequest(
                        call.Get(ActaSchema.Lock.NamespaceId),
                        call.Get(ActaSchema.Lock.LockKey),
                        call.Get(ActaSchema.Sql.LockSlotCount)
                    )
                ),
                "ReserveRate" => ReserveRate(
                    new RateRequest(
                        call.Get(ActaSchema.Lock.NamespaceId),
                        call.Get(ActaSchema.Lock.LockKey),
                        call.Get(ActaSchema.Sql.RateIntervalMilliseconds),
                        call.Get(ActaSchema.Sql.RateBurst),
                        call.Get(ActaSchema.Sql.RateGraceSeconds)
                    )
                ),
                "ReleaseLock" => Release(),
                _ => throw new NotSupportedException(call.Stem),
            };

        // The slot the SQL took, which the handler pairs with the hold token it minted; a lost race is the
        // free slot's row with no slot, and a held key is no row.
        private object? AcquireLockSlot(SlotRequest request)
        {
            _slotRequests.Add(request);
            if (slotThrows)
            {
                throw new ProviderDown();
            }
            if (_slotRequests.Count <= slotRacesLost)
            {
                return new long?[] { null };
            }
            return slotGranted ? 0L : null;
        }

        private bool Release()
        {
            SlotReleases++;
            return true;
        }

        private ReserveRateResponse ReserveRate(RateRequest request)
        {
            _rateRequests.Add(request);
            if (_rateRequests.Count == 1)
            {
                OnRateRequest?.Invoke();
            }
            if (rateThrows)
            {
                throw new ProviderDown();
            }
            // A scripted far turn re-arms (its wait is past the in-process window); a scripted near turn
            // is handed back with its wait once, and the call that follows the sleep finds it admitted.
            if (rateWaitMilliseconds is { } wait && _rateRequests.Count == 1)
            {
                return new ReserveRateResponse(false, DateTime.UtcNow.AddMilliseconds(wait), wait);
            }
            return rateResumeAtUtc is { } resumeAt
                ? new ReserveRateResponse(false, resumeAt, ExecutionAdmission.RateTurnWaitMilliseconds + 1)
                : new ReserveRateResponse(true, DateTime.UtcNow, 0);
        }
    }

    /// <summary>One concurrency-slot acquire the runner issued: the namespace, the concurrency key, and the limit.</summary>
    internal readonly record struct SlotRequest(int NamespaceId, string Key, int Limit);

    /// <summary>One rate reservation the runner issued: the namespace, the meter's name, and the meter's shape.</summary>
    internal readonly record struct RateRequest(int NamespaceId, string RateName, int IntervalMilliseconds, int Burst, int GraceSeconds);
}
