using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Acta;

/// <summary>
/// Executes one already-claimed job up to its completion: resolves the descriptor, opens the per-attempt DI scope,
/// reads what the attempt needs, builds the <see cref="RuntimeJobContext"/> and publishes it on the scope, then runs
/// <see cref="ExecutionAdmission"/>, which completes a refused attempt, and <see cref="HandlerInvocation"/>, which
/// completes an admitted one. Its loops take what <see cref="WorkerClaimer"/> claimed and hand each completion to
/// <see cref="WorkerFinalizer"/>, so an executor is free as soon as the completion is built. A claim this deployment
/// carries no handler for completes as a hand-back to Ready.
/// </summary>
internal sealed class WorkerExecutor(
    LocksOperations locks,
    IActaClock clock,
    IJobPayloadSerializerRegistry serializers,
    IServiceProvider rootServices,
    JobsOptions options,
    JobBehaviorPipeline pipeline,
    NonRetryableExceptions nonRetryableExceptions,
    WorkerContext context,
    InFlightJobRegistry registry,
    WorkerFinalizer finalizer,
    ILogger? log = null,
    ActaMetrics? metrics = null
)
{
    private readonly JobsOptions _options = options;
    private readonly IJobPayloadSerializerRegistry _serializers = serializers;
    private readonly IServiceProvider _rootServices = rootServices;
    private readonly ExecutionOperations _execution = rootServices.GetRequiredService<ExecutionOperations>();
    private readonly JobsOperations _jobs = rootServices.GetRequiredService<JobsOperations>();
    private readonly SignalsOperations _signals = rootServices.GetRequiredService<SignalsOperations>();
    private readonly AlertsOperations _alerts = rootServices.GetRequiredService<AlertsOperations>();
    private readonly TimeSpan _leaseRunway = InFlightJob.LeaseRunway(options);
    private TenantsOperations? _tenants;
    private readonly ActaLog.NonThrowingLogger _log = new(log ?? NullLogger.Instance);
    private readonly ExecutionAdmission _admission = new(
        new ActaLog.NonThrowingLogger(log ?? NullLogger.Instance),
        options.ConcurrencyKeyBounceDelaySeconds
    );
    private readonly HandlerInvocation _invocation = new(
        serializers,
        pipeline,
        nonRetryableExceptions,
        options.Advanced.MaxInlinePayloadBytes,
        new ActaLog.NonThrowingLogger(log ?? NullLogger.Instance),
        metrics
    );

    /// <summary>
    /// Claim and run exactly one Ready job: descriptor dispatch and the start/execute/complete
    /// lifecycle (including the concurrency-key lock). The deterministic single-shot primitive, holding no
    /// executor permit.
    /// </summary>
    public Task<RunOnceStatus> RunOnceAsync(string namespaceName, CancellationToken ct) =>
        RunOnceCoreAsync(namespaceName, explicitJobId: null, ct);

    /// <summary>
    /// Claim and run a specific Ready job by id (through <c>claim_job</c>), for callers that already know which job
    /// to run. Still a single tick: the claim uses READPAST, so a transiently-locked row yields
    /// <see cref="RunOnceStatus.NothingClaimed"/>, and the caller decides whether to tick again.
    /// </summary>
    public Task<RunOnceStatus> RunOnceAsync(string namespaceName, long jobId, CancellationToken ct) =>
        RunOnceCoreAsync(namespaceName, jobId, ct);

    private async Task<RunOnceStatus> RunOnceCoreAsync(string namespaceName, long? explicitJobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namespaceName);
        var (namespaceId, workerId) = context.ResolveWorker(namespaceName);

        // Only the scanning claim carries the exclusion: a caller naming a job id asked for that row,
        // and gets the bounce rather than an empty claim it cannot tell from a locked-away one.
        var excluded = explicitJobId is null ? context.UnsupportedDefinitionIdsSnapshot : null;
        var claim = await _execution.ClaimJobAsync(
            new ClaimOptions(namespaceId, workerId, MaxBatch: 1, ExcludedDefinitionIds: excluded),
            _options.Advanced.LeaseTtlSeconds,
            explicitJobId,
            ct
        );
        if (claim.Jobs.Count == 0)
        {
            metrics?.RecordClaim(namespaceName, "nothing-claimed");
            return RunOnceStatus.NothingClaimed;
        }

        metrics?.RecordClaim(namespaceName, "claimed");

        // No lease deadline: the CLI's jobs debug run pumps the heartbeat around a handler a debugger may hold paused
        // past it. The heartbeat still cancels the attempt once its row is gone.
        var entry = new InFlightJob(claim.Jobs[0], leaseRunway: null, ct);
        registry.TryAdd(entry);
        return await RunInlineAsync(entry, ct);
    }

    /// <summary>Executes and finalizes one entry on the caller's task, for the paths that hold no permit.</summary>
    public async Task<RunOnceStatus> RunInlineAsync(InFlightJob entry, CancellationToken ct) =>
        await ExecuteAsync(entry, ct) ? await finalizer.FinalizeAsync(entry, ct) : RunOnceStatus.NothingClaimed;

    /// <summary>
    /// One of the worker's executor loops: runs each entry the claimer hands over, one at a time, until the claimer
    /// completes the channel and it is empty, and hands each completion to the finalizers before returning the
    /// entry's permit. A fault is logged per entry, so one bad job never ends the loop.
    /// </summary>
    public async Task RunLoopAsync(CancellationToken hostCt, CancellationToken drainCt = default)
    {
        try
        {
            await foreach (var entry in registry.Claimed.Reader.ReadAllAsync(hostCt))
            {
                try
                {
                    var shouldFinalize =
                        entry.IsPrefetched && drainCt.IsCancellationRequested
                            ? Finalizing(entry, HandBack("Worker draining; prefetched claim returned to Ready.", delaySeconds: 0))
                            : await ExecuteAsync(entry, hostCt);
                    if (shouldFinalize)
                    {
                        try
                        {
                            await registry.Completed.Writer.WriteAsync(entry, hostCt);
                        }
                        catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
                        {
                            // A stop gives up the hand-off, so the finalizer never plans this completion's write nor
                            // writes its failure line; the line is written here, and the row lapses to recovery.
                            finalizer.LogUnwritten(entry);
                            throw;
                        }
                        registry.ReleasePermit(entry);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !hostCt.IsCancellationRequested)
                {
                    ActaLog.ExecutorFaulted(_log, ex, entry.Claim.JobRef.ToString());
                }
            }
        }
        catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
        {
            // A hard stop: entries still in the channel lapse to recovery.
        }
    }

    /// <summary>
    /// Runs one held entry up to its completion: true once the entry carries its completion and is Finalizing, for the
    /// finalizer to write; false after removing an entry that completes nothing here, because its row is gone, its
    /// start was refused, a handler write found the row held by another execution, or the worker stopped mid-handler,
    /// which leaves the row Executing for recovery. A claim
    /// whose definition this deployment carries no descriptor for completes as a hand-back, because claims are by
    /// namespace and a worker is therefore free to claim work it cannot run.
    /// </summary>
    public async Task<bool> ExecuteAsync(InFlightJob entry, CancellationToken hostCt)
    {
        var job = entry.Claim;
        try
        {
            var namespaceName = context.WorkerRegistration.NamespaceName;
            var (namespaceId, workerId) = context.Worker;
            // The claim's runway ran out before the handler started, behind a stalled write or a busy executor, or the
            // heartbeat found the row gone. The handler never ran, so the job goes back uncharged, and a row that moved
            // on meanwhile takes nothing from the hand-back; a hard stop leaves the row to recovery.
            if (entry.AttemptToken.IsCancellationRequested)
            {
                return !hostCt.IsCancellationRequested
                    && Finalizing(entry, HandBack("The claim's lease runway ran out before the handler started; returned to Ready."));
            }

            entry.State = InFlightJobState.Executing;
            // A retired definition's job never starts another attempt: the claim goes back unrun, and the finalizer
            // lands that re-arm Cancelled. Checked first, so a retired definition no worker carries stops bouncing.
            if (context.RetentionSecondsByRetiredDefinitionId.ContainsKey(job.DefinitionId))
            {
                return Finalizing(entry, HandBack("The job's definition is retired; the handler did not run."));
            }

            if (!context.DescriptorByDefinitionId.TryGetValue(job.DefinitionId, out var descriptor))
            {
                // One warning per definition, not per bounce: the exclusion makes the first bounce the whole
                // story, and the rest of an already-claimed batch would otherwise repeat it once per row. The job
                // name is not known - resolving it is what the missing descriptor would have done - so the line
                // names the job by its ref, which an operator takes to `jobs explain`.
                if (context.ExcludeDefinition(job.DefinitionId) && _log.IsEnabled(LogLevel.Warning))
                {
                    ActaLog.NoHandlerDeployed(
                        _log,
                        namespaceName,
                        job.JobRef.ToString(),
                        $"definition_id {job.DefinitionId}",
                        (long)_options.Advanced.SafetyPollInterval.TotalMilliseconds
                    );
                }
                return Finalizing(
                    entry,
                    HandBack("No handler for the job's definition in this deployment; returned to Ready for a worker that has one.")
                );
            }

            // One scope per attempt carrying the job identity. Opened on the runtime logger, which shares
            // the factory's external scope provider, so the handler's own ILogger<T> lines inherit these
            // fields too. Covers the lock and the attempt.
            var jobRef = _log.IsNull ? null : job.JobRef.ToString();
            using var logScope = _log.IsNull
                ? null
                : ActaLog.BeginJobScope(
                    _log,
                    job.JobId,
                    jobRef!,
                    descriptor.JobName,
                    namespaceName,
                    job.ExecutionNumber,
                    workerId,
                    job.CorrelationKey,
                    job.JobRef.Ledger
                );

            // Clamped to CancelAfter's ceiling regardless of where the value came from (descriptor or
            // operator override): an over-limit value would throw right here, after the claim, and every
            // reclaim would walk the job straight back into the same throw.
            var timeoutSeconds = Math.Min(
                descriptor.ExecutionTimeoutSeconds ?? JobDefinitionRegistration.DefaultExecutionTimeoutSeconds,
                JobDefinitionRegistration.MaxExecutionTimeoutSeconds
            );
            if (timeoutSeconds > 0)
            {
                entry.ArmTimeout(TimeSpan.FromSeconds(timeoutSeconds));
            }

            var attemptScope = _rootServices.CreateAsyncScope();
            try
            {
                RuntimeJobContext jobContext;
                try
                {
                    jobContext = await PrepareAsync(
                        entry,
                        descriptor,
                        namespaceName,
                        namespaceId,
                        workerId,
                        attemptScope.ServiceProvider,
                        entry.AttemptToken
                    );
                }
                catch (Exception ex) when (!hostCt.IsCancellationRequested)
                {
                    ActaLog.AttemptSetupFailed(_log, ex, jobRef ?? job.JobRef.ToString());
                    return Finalizing(
                        entry,
                        HandBack($"Attempt setup failed before the handler ran ({ex.GetType().Name}); returned to Ready.")
                    );
                }

                ExecutionCompletion? completion;
                var startedAt = Stopwatch.GetTimestamp();
                var invoked = false;
                try
                {
                    completion = await _admission.AdmitAsync(descriptor, job, jobContext, hostCt);
                    if (completion is null)
                    {
                        invoked = true;
                        using var span = JobTrace.StartExecute(job, namespaceName, descriptor.JobName);
                        completion = await _invocation.InvokeAsync(attemptScope.ServiceProvider, descriptor, job, jobContext, hostCt);
                        if (span is not null && completion is not null)
                        {
                            span.SetTag(JobTrace.OutcomeTag, WorkerFinalizer.OutcomeTag(completion));
                            if (completion.Outcome == CompletionKind.Failed)
                            {
                                JobTrace.Fail(span, completion.HandlerException, completion.ReasonMessage ?? completion.Reason);
                            }
                        }
                    }
                }
                finally
                {
                    if (invoked)
                    {
                        registry.RecordHandlerDuration(Stopwatch.GetTimestamp() - startedAt);
                    }
                    // Mutual exclusion covers the handler, not the completion write: the concurrency slot admission took goes back on
                    // every exit, a refusal, the handler's end, or worker shutdown. Release is best-effort, non-throwing, and
                    // a no-op when no slot was taken; a hard host stop cancels it and a failed release self-heals via the lock's TTL.
                    await jobContext.ReleaseConcurrencySlotAsync(hostCt);
                }

                if (completion is null)
                {
                    return false;
                }

                entry.Descriptor = descriptor;
                entry.Context = jobContext;
                return Finalizing(entry, completion);
            }
            finally
            {
                await DisposeAttemptScopeAsync(attemptScope, job.JobRef, jobRef);
            }
        }
        finally
        {
            if (entry.State != InFlightJobState.Finalizing)
            {
                registry.Remove(entry);
            }
        }
    }

    /// <summary>
    /// What an attempt needs before its handler runs: a slot's firing envelope and the tenant name, each read repeated
    /// like the writes until the attempt's token ends, then the context, published on the attempt scope so DI-resolved handlers
    /// (e.g. MediatR) inject it from the same scope the handler resolves from.
    /// </summary>
    private async Task<RuntimeJobContext> PrepareAsync(
        InFlightJob entry,
        JobDescriptor descriptor,
        string namespaceName,
        int namespaceId,
        int workerId,
        IServiceProvider attemptServices,
        CancellationToken ct
    )
    {
        var job = entry.Claim;
        var firing = await ReadFiringAsync(job, workerId, ct);
        if (firing is { FirstAttempt: true })
        {
            // The attempt the admission readied is the firing's start; a retry, a continuation after a sleep or a
            // wait, and a reclaim measure the budget, not the queue.
            metrics?.RecordFiringStartDelay(namespaceName, descriptor.JobName, DateTime.UtcNow - firing.Firing.AdmittedAtUtc);
        }

        // Resolve the external tenant name off the process-lifetime cache (one point read per
        // distinct tenant); the claim projection itself stays join-free.
        var tenantName = job.TenantId is { } jobTenantId
            ? await WorkerFinalizer.RepeatAsync(
                async token =>
                    (
                        await (_tenants ??= _rootServices.GetRequiredService<TenantsOperations>()).GetTenantNameAsync(jobTenantId, token)
                    )?.TenantName,
                _log,
                job.JobRef,
                ct,
                metrics
            )
            : null;

        // A permanent job never carries the whole-job deadline: it anchors to job creation
        // and the permanent job's row lives forever, so the Strict paths would cancel it
        // terminally and the advisory surface (ctx.IsOverdue, ctx.TimeUntilDeadline) would
        // report permanently overdue to every firing. The deploy rejects a deadline on a
        // permanent job's definition; a null here covers one that gained a deadline through an
        // override, in the one place every consumer reads from. A per-occurrence root ends like
        // an ordinary job, so its deadline counts from its admission.
        DateTime? deadlineAtUtc =
            job.Kind != JobKind.Permanent && descriptor.DeadlineSeconds is { } deadlineSecs && deadlineSecs > 0
                ? job.CreatedAtUtc.AddSeconds(deadlineSecs)
                : null;
        var jobContext = new RuntimeJobContext(
            job,
            descriptor.JobName,
            namespaceName,
            namespaceId,
            _options.Advanced.LeaseTtlSeconds,
            _jobs,
            _signals,
            _alerts,
            _execution,
            _serializers,
            locks,
            firing?.Firing,
            deadlineAtUtc,
            entry.AttemptToken,
            _options.Advanced.MaxInlinePayloadBytes,
            entry,
            descriptor,
            _log,
            metrics,
            tenantName,
            workerId,
            clock,
            _leaseRunway,
            nonRetryableExceptions
        )
        {
            AttemptServices = attemptServices,
        };
        attemptServices.GetRequiredService<JobContextAccessor>().JobContext = jobContext;
        return jobContext;
    }

    /// <summary>
    /// The firing envelope of a slot or of a per-occurrence root, read under the attempt's fence: the contributors the
    /// admission froze, the same on every retry and reclaim, and whether this attempt is the firing's first. Null for
    /// an enqueued job, and for a firing whose claim the attempt lost, which the completion write then refuses.
    /// </summary>
    private async Task<GetScheduleFiringResponse?> ReadFiringAsync(ClaimedJob job, int workerId, CancellationToken ct) =>
        job.Kind is JobKind.Permanent or JobKind.Occurrence
            ? await WorkerFinalizer.RepeatAsync(
                async token => await _execution.GetScheduleFiringAsync(new ExecutionFence(job.JobId, job.ExecutionNumber, workerId), token),
                _log,
                job.JobRef,
                ct,
                metrics
            )
            : null;

    // The outcome is decided before the attempt's services are disposed, so a service that throws while disposing is
    // logged and the outcome stands: an escaping throw would leave the entry Finalizing, never written or released.
    private async Task DisposeAttemptScopeAsync(AsyncServiceScope attemptScope, JobRef refValue, string? jobRef)
    {
        try
        {
            await attemptScope.DisposeAsync();
        }
        catch (Exception ex)
        {
            ActaLog.AttemptServicesDisposeFailed(_log, ex, jobRef ?? refValue.ToString());
        }
    }

    /// <summary>
    /// A claim this worker will not run goes back to Ready budget-neutral, through the finalizer, which writes it as a
    /// hand-back because the entry carries no descriptor.
    /// </summary>
    internal static ExecutionCompletion HandBack(string reasonMessage, int? delaySeconds = null) =>
        new(CompletionKind.Rescheduled) { ReasonMessage = reasonMessage, RescheduleDelaySeconds = delaySeconds };

    private static bool Finalizing(InFlightJob entry, ExecutionCompletion completion)
    {
        entry.Completion = completion;
        entry.State = InFlightJobState.Finalizing;
        return true;
    }
}
