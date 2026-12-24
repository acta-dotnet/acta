using System.Collections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Acta;

/// <summary>
/// Every log line Acta writes, as source-generated <see cref="LoggerMessageAttribute"/> methods, so a disabled level costs
/// one check and no formatting. Each parameter is a field in an operator's index, named and typed from the vocabulary
/// <c>LogVocabularyTests</c> holds. The success path logs nothing per job; failures, misconfigurations and rare events do.
/// </summary>
internal static partial class ActaLog
{
    /// <summary>
    /// Opens the per-attempt scope that stamps the job's identity on every line written while it runs. Loggers from one
    /// factory share an external scope provider, so the handler's own <c>ILogger&lt;T&gt;</c> lines carry it too.
    /// </summary>
    public static IDisposable? BeginJobScope(
        ILogger log,
        long actaJobId,
        string actaJobRef,
        string actaJobName,
        string actaNamespace,
        long actaExecutionNumber,
        long actaWorkerId,
        string? actaCorrelationKey,
        string? actaLedger
    ) =>
        ReferenceEquals(log, NullLogger.Instance) || (log is NonThrowingLogger { IsNull: true })
            ? null
            : log.BeginScope(
                JobScopeState(
                    actaJobId,
                    actaJobRef,
                    actaJobName,
                    actaNamespace,
                    actaExecutionNumber,
                    actaWorkerId,
                    actaCorrelationKey,
                    actaLedger
                )
            );

    internal static JobLogScopeState JobScopeState(
        long actaJobId,
        string actaJobRef,
        string actaJobName,
        string actaNamespace,
        long actaExecutionNumber,
        long actaWorkerId,
        string? actaCorrelationKey,
        string? actaLedger
    ) => new(actaJobId, actaJobRef, actaJobName, actaNamespace, actaExecutionNumber, actaWorkerId, actaCorrelationKey, actaLedger);

    /// <summary>
    /// Struct scope state carrying the per-attempt identity fields without allocating a list, array, or boxed longs
    /// unless a log sink actually enumerates the scope.
    /// </summary>
    internal readonly struct JobLogScopeState(
        long actaJobId,
        string actaJobRef,
        string actaJobName,
        string actaNamespace,
        long actaExecutionNumber,
        long actaWorkerId,
        string? actaCorrelationKey,
        string? actaLedger
    ) : IReadOnlyList<KeyValuePair<string, object>>
    {
        public int Count => 6 + (actaCorrelationKey is not null ? 1 : 0) + (actaLedger is not null ? 1 : 0);

        public KeyValuePair<string, object> this[int index] =>
            index switch
            {
                0 => new("ActaJobId", actaJobId),
                1 => new("ActaJobRef", actaJobRef),
                2 => new("ActaJobName", actaJobName),
                3 => new("ActaNamespace", actaNamespace),
                4 => new("ActaExecutionNumber", actaExecutionNumber),
                5 => new("ActaWorkerId", actaWorkerId),
                6 when actaCorrelationKey is not null => new("ActaCorrelationKey", actaCorrelationKey),
                6 when actaLedger is not null => new("ActaLedger", actaLedger),
                7 when actaCorrelationKey is not null && actaLedger is not null => new("ActaLedger", actaLedger),
                _ => throw new ArgumentOutOfRangeException(nameof(index)),
            };

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator()
        {
            var count = Count;
            for (var i = 0; i < count; i++)
            {
                yield return this[i];
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Acta worker started in namespace ({ActaNamespace}) ({ActaDetail}).")]
    public static partial void WorkerStarted(ILogger log, string actaNamespace, string actaDetail);

    [LoggerMessage(Message = "Acta worker in namespace ({ActaNamespace}) changed its executors ({ActaDetail}).")]
    public static partial void WorkerExecutorsChanged(ILogger log, LogLevel level, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta worker in namespace ({ActaNamespace}) has had no free executor for {ActaDurationMs}ms ({ActaDetail}), so it claims no further job until one is free. A worker adds executors only when it claims: for handlers that wait long on outside calls, set JobsOptions.MinConcurrentExecutors to the count they need."
    )]
    public static partial void WorkerExecutorsAllBusy(ILogger log, string actaNamespace, long actaDurationMs, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta: started with '{ActaDetail}', but the app does not call AddCli() in AddActa: the arguments are ignored and the workers start."
    )]
    public static partial void CliVerbIgnored(ILogger log, string actaDetail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Acta: enqueue-only process; no workers registered.")]
    public static partial void EnqueueOnlyProcess(ILogger log);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acta recovery in namespace ({ActaNamespace}): {ActaDetail}.")]
    public static partial void RecoveryPassChangedWork(ILogger log, string actaNamespace, string actaDetail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Acta applied migrations at startup ({ActaDetail}).")]
    public static partial void MigrationsApplied(ILogger log, string actaDetail);

    [LoggerMessage(Level = LogLevel.Error, Message = "WorkerRuntime: claim iteration failed; backing off {ActaDurationMs}ms before retry.")]
    public static partial void ClaimIterationFailed(ILogger log, Exception exception, long actaDurationMs);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "WorkerRuntime: admission pass failed for namespace ({ActaNamespace}); retrying after the safety poll, at least a second."
    )]
    public static partial void AdmissionPassFailed(ILogger log, Exception exception, string actaNamespace);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "WorkerRuntime: a schedule of job {ActaJobName} cannot be evaluated and is retried after a minute ({ActaDetail})."
    )]
    public static partial void ScheduleEvaluationFailed(ILogger log, string actaJobName, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta worker clock skew {ActaDurationMs}ms exceeds the warn threshold for namespace ({ActaNamespace}) ({ActaDetail}); lease and schedule timing may drift."
    )]
    public static partial void ClockSkewOverWarnThreshold(ILogger log, long actaDurationMs, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta worker clock skew {ActaDurationMs}ms exceeds the fail threshold for namespace ({ActaNamespace}) ({ActaDetail}), but Advanced.AllowClockSkew is set; proceeding."
    )]
    public static partial void ClockSkewOverFailThresholdAllowed(ILogger log, long actaDurationMs, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Failed to release the ({ActaDetail}) held for job ({ActaJobRef}); continuing because the lock TTL will clean it up."
    )]
    public static partial void LockReleaseFailed(ILogger log, Exception exception, string actaDetail, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "At-most-once step on job ({ActaJobName}) ({ActaJobRef}) failed; no retry runs it, but a restart of the job does ({ActaDetail})."
    )]
    public static partial void StepFailed(ILogger log, string actaJobName, string actaJobRef, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "A result of job ({ActaJobName}) ({ActaJobRef}) is past Advanced.MaxInlinePayloadBytes ({ActaDetail}). The cap does not refuse a result, since the work behind it is already done; results are outgrowing it."
    )]
    public static partial void ResultOverCap(ILogger log, string actaJobName, string actaJobRef, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Child wait timeout cancel skipped: the awaited job ({ActaDetail}) is not a child of this one, so its wait could only ever expire."
    )]
    public static partial void ChildWaitCancelSkipped(ILogger log, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "WorkerRuntime: job ({ActaJobRef}) overdue at admission; cancelling without running the handler."
    )]
    public static partial void JobOverdueAtAdmission(ILogger log, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "WorkerRuntime: concurrency admission bounced job ({ActaJobRef}); the lock slot acquire for concurrency key ({ActaDetail}) failed, so the job re-armed Ready in {ActaDurationMs}ms."
    )]
    public static partial void ConcurrencyAdmissionFailed(
        ILogger log,
        Exception exception,
        string actaJobRef,
        string actaDetail,
        long actaDurationMs
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "WorkerRuntime: rate admission bounced job ({ActaJobRef}); the reservation for rate name ({ActaDetail}) failed, so the job re-armed Ready in {ActaDurationMs}ms."
    )]
    public static partial void RateAdmissionFailed(
        ILogger log,
        Exception exception,
        string actaJobRef,
        string actaDetail,
        long actaDurationMs
    );

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "WorkerRuntime: job ({ActaJobRef}) interrupted by worker shutdown; left Executing for recovery."
    )]
    public static partial void JobInterruptedByShutdown(ILogger log, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "WorkerRuntime: job ({ActaJobRef}) changed its step ({ActaDetail}) before the step completed; the attempt fails as aborted."
    )]
    public static partial void StepOwnershipLost(ILogger log, string actaJobRef, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Handler for job ({ActaJobName}) ({ActaJobRef}) did not handle StepInterruptedException for step ({ActaDetail}); failing terminally."
    )]
    public static partial void StepInterruptUnhandled(ILogger log, string actaJobName, string actaJobRef, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "WorkerRuntime: job ({ActaJobRef}) attempt {ActaExecutionNumber} lost the job to another execution; a write was fenced out and the attempt stopped without a completion."
    )]
    public static partial void AttemptFenced(ILogger log, string actaJobRef, long actaExecutionNumber);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Handler for job ({ActaJobName}) ({ActaJobRef}) exceeded its execution timeout.")]
    public static partial void ExecutionTimedOut(ILogger log, string actaJobName, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "WorkerRuntime: job ({ActaJobRef}) attempt aborted mid-flight; handler stopped cooperatively."
    )]
    public static partial void AttemptAborted(ILogger log, string actaJobRef);

    /// <summary>
    /// A retried attempt's warning, with the exception's type and message in <paramref name="actaDetail"/> and without the
    /// exception itself: an outage downstream fails every job's attempt, and a stack apiece would bury the log.
    /// <see cref="HandlerThrewRetryingStack"/> logs the stack at Debug.
    /// </summary>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Handler for job ({ActaJobName}) ({ActaJobRef}) threw on attempt ({ActaDetail}); the job retries in {ActaDurationMs}ms."
    )]
    public static partial void HandlerThrewRetrying(
        ILogger log,
        string actaJobName,
        string actaJobRef,
        string actaDetail,
        long actaDurationMs
    );

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Handler for job ({ActaJobName}) ({ActaJobRef}) threw on attempt ({ActaDetail}), which the job retries."
    )]
    public static partial void HandlerThrewRetryingStack(
        ILogger log,
        Exception exception,
        string actaJobName,
        string actaJobRef,
        string actaDetail
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Job ({ActaJobName}) ({ActaJobRef}) was cancelled, so its failed attempt leads to no retry."
    )]
    public static partial void RetryTakenBack(ILogger log, string actaJobName, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Handler for job ({ActaJobName}) ({ActaJobRef}) threw, and the job does not retry ({ActaDetail})."
    )]
    public static partial void HandlerThrewFinal(
        ILogger log,
        Exception exception,
        string actaJobName,
        string actaJobRef,
        string actaDetail
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Handler for job ({ActaJobName}) ({ActaJobRef}) threw on attempt ({ActaDetail}), and the worker stopped before writing the failure; the job is reclaimed after its lease expires."
    )]
    public static partial void HandlerThrewUnwritten(
        ILogger log,
        Exception exception,
        string actaJobName,
        string actaJobRef,
        string actaDetail
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Input deserialization for job ({ActaJobName}) ({ActaJobRef}) failed; transitioning the attempt to Failed."
    )]
    public static partial void InputDeserializationFailed(ILogger log, Exception exception, string actaJobName, string actaJobRef);

    [LoggerMessage(Level = LogLevel.Error, Message = "WorkerRuntime: executor faulted on job ({ActaJobRef}).")]
    public static partial void ExecutorFaulted(ILogger log, Exception exception, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "WorkerRuntime: ({ActaNamespace}) job ({ActaJobRef}) ({ActaDetail}) claimed with no handler in this deployment; returned to Ready in {ActaDurationMs}ms; excluded from this worker's claims until restart."
    )]
    public static partial void NoHandlerDeployed(
        ILogger log,
        string actaNamespace,
        string actaJobRef,
        string actaDetail,
        long actaDurationMs
    );

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "WorkerRuntime: attempt setup failed before the handler ran for job ({ActaJobRef}); returning it to Ready."
    )]
    public static partial void AttemptSetupFailed(ILogger log, Exception exception, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "WorkerRuntime: disposing the attempt's services threw for job ({ActaJobRef}); its outcome stands."
    )]
    public static partial void AttemptServicesDisposeFailed(ILogger log, Exception exception, string actaJobRef);

    [LoggerMessage(Level = LogLevel.Error, Message = "WorkerRuntime: finalizer faulted on ({ActaDetail}).")]
    public static partial void FinalizerFaulted(ILogger log, Exception exception, string actaDetail);

    [LoggerMessage(Level = LogLevel.Error, Message = "WorkerRuntime: a batch of ({ActaDetail}) kept failing; writing each alone.")]
    public static partial void CompletionBatchFailing(ILogger log, Exception exception, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "WorkerRuntime: the completion of job ({ActaJobRef}) keeps failing alone; it repeats apart from the others."
    )]
    public static partial void CompletionFailingAlone(ILogger log, Exception exception, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "WorkerRuntime: ({ActaNamespace}) job ({ActaJobRef}) completion skipped ({ActaDetail})."
    )]
    public static partial void CompletionSkipped(ILogger log, string actaNamespace, string actaJobRef, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "WorkerRuntime: follow-ups for job ({ActaJobRef}) failed after its completion landed."
    )]
    public static partial void FollowUpsFailed(ILogger log, Exception exception, string actaJobRef);

    [LoggerMessage(
        Message = "WorkerRuntime: a database call for job ({ActaJobRef}) failed ({ActaDetail}); retrying in {ActaDurationMs}ms until it lands or this worker stops."
    )]
    public static partial void DatabaseCallRetrying(
        ILogger log,
        LogLevel level,
        Exception exception,
        string actaJobRef,
        string actaDetail,
        long actaDurationMs
    );

    [LoggerMessage(Level = LogLevel.Error, Message = "WorkerRuntime: heartbeat tick failed; retrying next tick.")]
    public static partial void HeartbeatTickFailed(ILogger log, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "WorkerRuntime: could not extend worker leases this tick; the lease deadlines stand."
    )]
    public static partial void LeaseExtensionFailed(ILogger log, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Namespace ({ActaNamespace}): the recovery pass failed; the next one runs when it comes due."
    )]
    public static partial void RecoveryPassFailed(ILogger log, Exception exception, string actaNamespace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "WorkerRuntime: cancelling job ({ActaJobRef}); a held lock was lost.")]
    public static partial void HeldLockLost(ILogger log, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Handler for job ({ActaJobName}) ({ActaJobRef}) is still running long after its execution timeout and ignores cancellation. The job, its concurrency slot, and its locks stay held until the handler returns or this process restarts."
    )]
    public static partial void HandlerIgnoredTimeout(ILogger log, string actaJobName, string actaJobRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta: the ({ActaDetail}) stamp failed for worker namespace ({ActaNamespace}); lease recovery will reconcile it."
    )]
    public static partial void WorkerStampFailed(ILogger log, Exception exception, string actaDetail, string? actaNamespace);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acta: ({ActaDetail}) stamps exceeded their shutdown budget; continuing shutdown.")]
    public static partial void WorkerStampsOverBudget(ILogger log, string actaDetail);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acta: a worker loop faulted during drain; continuing shutdown.")]
    public static partial void WorkerLoopFaultedDuringDrain(ILogger log, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Namespace ({ActaNamespace}): a deploy step has deployed it ({ActaDetail}), so this start under MigrateOnStartup writes no definition or schedule there. Run the app with 'jobs deploy' to deploy this build ("
            + ActaBuilder.CliVerbNeeds
            + ")."
    )]
    public static partial void StartupDeploySkipped(ILogger log, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Namespace ({ActaNamespace}): deploy wrote changes ({ActaDetail}) while deployment version remained identical to the previous deploy; set JobsOptions.DeploymentVersion or SourceRevisionId so rolling workers and deploy gates can distinguish builds."
    )]
    public static partial void DeployChangedAtSameVersion(ILogger log, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta ledger is now named ({ActaLedger}). The name is permanent: every ref this ledger hands out carries it, and a host configured with another name is refused."
    )]
    public static partial void LedgerNamed(ILogger log, string actaLedger);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Namespace ({ActaNamespace}): this worker's build is not the one currently deployed ({ActaDetail}). Where its declaration of a job differs, the deployed values apply for the policy an operator can override and for the rate meter, and the rest is this build's own."
    )]
    public static partial void WorkerStartedOnOtherVersion(ILogger log, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta sys.alerts: transport kind ({ActaDetail}) threw delivering alert ({ActaAlertRef}); will retry."
    )]
    public static partial void AlertTransportThrew(ILogger log, Exception exception, string actaDetail, string actaAlertRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta sys.alerts: channel ({ActaDetail}) is not configured for namespace ({ActaNamespace}); marking alert ({ActaAlertRef}) failed."
    )]
    public static partial void AlertChannelNotConfigured(ILogger log, string actaDetail, string actaNamespace, string actaAlertRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta sys.alerts: no transport is registered for ({ActaDetail}); marking alert ({ActaAlertRef}) delivery failed."
    )]
    public static partial void AlertTransportMissing(ILogger log, string actaDetail, string actaAlertRef);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Acta sys.alerts: alert ({ActaAlertRef}) in namespace ({ActaNamespace}) is suppressed: channel ({ActaDetail})."
    )]
    public static partial void AlertSuppressedByChannel(ILogger log, string actaAlertRef, string actaNamespace, string actaDetail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Acta sys.alerts: alert ({ActaAlertRef}) is suppressed: ({ActaDetail}).")]
    public static partial void AlertSuppressedBySeverity(ILogger log, string actaAlertRef, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta alerting: job ({ActaJobName}) routes to unconfigured channel ({ActaDetail}) in namespace ({ActaNamespace}); add it to worker startup configuration with w.AddAlertChannel(...)."
    )]
    public static partial void AlertRouteToUnconfiguredChannel(ILogger log, string actaJobName, string actaDetail, string actaNamespace);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Acta sys.alerts: the generate drain stopped at its bound in namespace ({ActaNamespace}) after {ActaDurationMs} ms ({ActaDetail}); the next pass resumes from the cursor."
    )]
    public static partial void AlertDrainStoppedAtBound(ILogger log, string actaNamespace, long actaDurationMs, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta sys.alerts: delivery stopped at its time budget in namespace ({ActaNamespace}) after {ActaDurationMs} ms; the alerts it did not reach are sent on the next pass."
    )]
    public static partial void AlertDeliveryStoppedAtBudget(ILogger log, string actaNamespace, long actaDurationMs);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Acta sys.alerts: replayed skipped alert event ({ActaDetail}) in namespace ({ActaNamespace})."
    )]
    public static partial void AlertEventReplayed(ILogger log, string actaDetail, string actaNamespace);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Acta sys.alerts: passed alert event ({ActaDetail}) in namespace ({ActaNamespace}): its job is gone."
    )]
    public static partial void AlertEventJobGone(ILogger log, string actaDetail, string actaNamespace);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta sys.alerts: skipped poison alert event ({ActaDetail}) in namespace ({ActaNamespace})."
    )]
    public static partial void PoisonAlertEventSkipped(ILogger log, Exception exception, string actaDetail, string actaNamespace);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Slack channel ({ActaDetail}) has no endpoint that is an http or https URL; cannot deliver alert ({ActaAlertRef})."
    )]
    public static partial void SlackChannelHasNoEndpoint(ILogger log, string actaDetail, string actaAlertRef);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Slack did not accept alert ({ActaAlertRef}) on channel ({ActaDetail}).")]
    public static partial void SlackDeliveryRefused(ILogger log, string actaDetail, string actaAlertRef);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Slack delivery to channel ({ActaDetail}) failed transiently for alert ({ActaAlertRef})."
    )]
    public static partial void SlackDeliveryFailed(ILogger log, Exception exception, string actaDetail, string actaAlertRef);

    [LoggerMessage(Message = "Acta alert ns={ActaNamespace} alert={ActaAlertRef} job={ActaJobRef} kind={ActaAlertKind}: ({ActaDetail})")]
    public static partial void AlertNotified(
        ILogger log,
        LogLevel level,
        string actaNamespace,
        string actaAlertRef,
        string? actaJobRef,
        string actaAlertKind,
        string actaDetail
    );

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Wake publish failed for channel ({ActaDetail}); relying on the waiter's poll floor."
    )]
    public static partial void WakePublishFailed(ILogger log, Exception exception, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Namespace ({ActaNamespace}): crash recovery is off, so crashed workers are never marked dead and their in-flight jobs are never reclaimed. Those jobs stay Executing behind a lapsed lease permanently. Set JobsOptions.Advanced.RunSystemJobs = true, or run an equivalent reclaim sweep yourself."
    )]
    public static partial void CrashRecoveryOff(ILogger log, string actaNamespace);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Namespace ({ActaNamespace}): recurring job ({ActaJobName}) is paused by an operator and stays paused; it runs again only when an operator resumes it."
    )]
    public static partial void RecurringJobPaused(ILogger log, string actaNamespace, string actaJobName);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Payload contract drift for job ({ActaJobName}) in namespace ({ActaNamespace}): ({ActaDetail}). Enqueues made from now on use the new contract."
    )]
    public static partial void PayloadContractDrift(ILogger log, string actaJobName, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Durable names removed from job ({ActaJobName}) in namespace ({ActaNamespace}): ({ActaDetail}). A job in flight that recorded one of them finds nothing under the name this build uses."
    )]
    public static partial void DurableNamesRemoved(ILogger log, string actaJobName, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "At-most-once guard removed from steps of job ({ActaJobName}) in namespace ({ActaNamespace}): ({ActaDetail}). A job in flight that started one of them and recorded no outcome can run it again."
    )]
    public static partial void StepGuardsWeakened(ILogger log, string actaJobName, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta rate limiting: meter ({ActaDetail}) has participants at different effective rates in namespace ({ActaNamespace}); a meter whose participants disagree is retuned by overriding any participant."
    )]
    public static partial void MeterRatesDisagree(ILogger log, string actaDetail, string actaNamespace);

    [LoggerMessage(Level = LogLevel.Error, Message = "Acta sys.outbox: the relay quarantined rows this tick ({ActaDetail}).")]
    public static partial void OutboxRowsQuarantined(ILogger log, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta sys.outbox: target enqueue failed for source ({ActaDetail}); releasing claim and failing tick."
    )]
    public static partial void OutboxTargetEnqueueFailed(ILogger log, Exception exception, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Acta sys.outbox: rejected a row group in namespace ({ActaNamespace}) ({ActaDetail})."
    )]
    public static partial void OutboxRowGroupRejected(ILogger log, string actaNamespace, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta sys.retention: purged ({ActaDetail}) in namespace ({ActaNamespace}) that aged out before delivery settled (alert-retention-cap)."
    )]
    public static partial void UndeliveredAlertsPurged(ILogger log, string actaDetail, string actaNamespace);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta: driver-version-preflight found an uncertified database driver ({ActaDetail}) (driver-major-mismatch)."
    )]
    public static partial void UncertifiedDriver(ILogger log, string actaDetail);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta: rolling back a failed database attempt threw while disposing its transaction; teardown continues and the attempt's own failure is what propagates to the caller."
    )]
    public static partial void TransactionRollbackFailed(ILogger log, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Acta: disposing the connection of a failed database attempt threw; that connection may never return to the pool, and the attempt's own failure is what propagates to the caller."
    )]
    public static partial void ConnectionDisposeFailed(ILogger log, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acta: disposing an unbound command failed.")]
    public static partial void UnboundCommandDisposeFailed(ILogger log, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Acta: disposing a failed command or reader failed.")]
    public static partial void CommandDisposeFailed(ILogger log, Exception exception);

    /// <summary>
    /// The logger a worker's loops write through, which never lets a sink's failure out: a host's logger rethrows a
    /// provider's exception as an <see cref="AggregateException"/>, and a line on a completion's way to its write must not
    /// drop the completion or end a loop. A line that throws is lost, a scope that throws opening is none, and a level
    /// that throws reads as off; only the inner logger's own calls are guarded.
    /// </summary>
    internal sealed class NonThrowingLogger(ILogger inner) : ILogger
    {
        public bool IsNull => ReferenceEquals(inner, NullLogger.Instance) || inner is NullLogger;

        public bool IsEnabled(LogLevel logLevel)
        {
            try
            {
                return inner.IsEnabled(logLevel);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            try
            {
                inner.Log(logLevel, eventId, state, exception, formatter);
            }
            catch (Exception) { }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            try
            {
                return inner.BeginScope(state) is { } scope ? new Scope(scope) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private sealed class Scope(IDisposable inner) : IDisposable
        {
            public void Dispose()
            {
                try
                {
                    inner.Dispose();
                }
                catch (Exception) { }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "ActaHost background worker runtime faulted; workers are no longer running.")]
    public static partial void RuntimeHostFaulted(ILogger log, Exception exception);
}
