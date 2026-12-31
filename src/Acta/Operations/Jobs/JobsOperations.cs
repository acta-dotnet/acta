using System.Data.Common;

namespace Acta;

/// <summary>
/// The Jobs operations: <see cref="IJobs"/> for applications, plus the engine's calls. Typed overloads build their request
/// through <see cref="JobRequestRouting"/>.
/// </summary>
internal sealed class JobsOperations(
    JobRequestRouting routing,
    EnqueueJobHandler enqueueJob,
    EnqueueJobsHandler enqueueJobs,
    IWorkerWakeup wakeup,
    GetJobIdHandler getJobId,
    GetJobHandler getJob,
    ListJobsHandler listJobs,
    ExplainJobHandler explainJob,
    GetJobLineageMapHandler getJobLineageMap,
    GetJobStatusHandler getJobStatus,
    GetJobInputHandler getJobInput,
    GetJobResultHandler getJobResult,
    ListJobCheckpointsHandler listJobCheckpoints,
    GetJobCheckpointValueHandler getJobCheckpointValue,
    GetJobVariableOrDefaultHandler getJobVariableOrDefault,
    GetJobStepResultOrDefaultHandler getJobStepResultOrDefault,
    ListJobStepsHandler listJobSteps,
    CancelJobHandler cancelJob,
    PauseJobHandler pauseJob,
    ResumeJobHandler resumeJob,
    RestartJobHandler restartJob,
    RescheduleJobHandler rescheduleJob,
    ReprioritizeJobHandler reprioritizeJob,
    UpdateJobInputHandler updateJobInput,
    RaiseJobSignalHandler raiseJobSignal,
    ClearJobSignalHandler clearJobSignal,
    ResetJobStateHandler resetJobState,
    ListJobsByRefHandler listJobsByRef,
    ListJobResultsHandler listJobResults,
    IDbSession session,
    AlertsOperations alerts,
    CalendarsOperations calendars,
    DefinitionsOperations definitions,
    LedgerOperations ledger,
    NamespacesOperations namespaces,
    OutboxOperations outbox,
    SchedulesOperations schedules,
    SequencesOperations sequences,
    TagsOperations tags,
    TenantsOperations tenants,
    WorkersOperations workers,
    PeerLedgers peers,
    // A hub registers none.
    SelectedProvider? provider = null
) : ActorOperations<JobsOperations>, IJobs
{
    public async Task<JobHandle> EnqueueAsync(EnqueueJobRequest request, CancellationToken ct = default)
    {
        // The handle carries the committed id, so each of its verbs is one round trip.
        var enqueued = await enqueueJob.HandleAsync(new EnqueueJobCommand(request, Batch: enqueueJobs), ct);
        return new JobHandle(this, enqueued.JobId, enqueued.JobRef, enqueued.Action);
    }

    public Task<JobHandle> EnqueueAsync<TInput>(
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => EnqueueAsync(Independent().CreateRequest(input, configure), ct);

    public Task<JobHandle> EnqueueAsync<TInput>(
        JobCall<TInput> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => EnqueueAsync(Independent().CreateRequest(job, configure), ct);

    public Task<JobHandle<TResult>> EnqueueAsync<TInput, TResult>(
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
        where TResult : notnull => HandleAsync<TResult>(Independent().CreateRequest(job, configure), ct);

    private JobsOperations Independent()
    {
        StepContext.RequireEnqueueTransaction(session);
        return this;
    }

    public Task<JobOutcome> WaitAsync(JobLookup job, TimeSpan? timeout = null, CancellationToken ct = default) =>
        JobRunAndWait.WaitAsync(this, wakeup, job, timeout, ct);

    public Task<JobOutcome<TResult>> WaitAsync<TResult>(JobLookup job, TimeSpan? timeout = null, CancellationToken ct = default)
        where TResult : notnull => JobRunAndWait.WaitAsync<TResult>(this, wakeup, routing, getJobResult, job, timeout, ct);

    public EnqueueJobRequest CreateRequest<TInput>(TInput input, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull => routing.FromInput(input, Options(configure));

    public EnqueueJobRequest CreateRequest<TInput>(JobCall<TInput> job, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull => routing.FromCall(job, Options(configure));

    public EnqueueJobRequest CreateRequest<TInput, TResult>(
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null
    )
        where TInput : notnull
        where TResult : notnull => routing.FromCall(job, Options(configure));

    public Task<EnqueueJobsResponse> EnqueueJobsAsync(IReadOnlyList<EnqueueJobRequest> requests, CancellationToken ct = default) =>
        enqueueJobs.HandleAsync(new EnqueueJobsCommand(requests), ct);

    public Task<EnqueueJobResponse> EnqueueAsync(DbTransaction transaction, EnqueueJobRequest request, CancellationToken ct = default) =>
        EnqueueAsync(transaction, () => request, ct);

    internal Task<EnqueueJobResponse> EnqueueJobAsync(DbTransaction transaction, EnqueueJobRequest request, CancellationToken ct) =>
        enqueueJob.HandleAsync(new EnqueueJobCommand(request, transaction), ct);

    public Task<EnqueueJobResponse> EnqueueAsync<TInput>(
        DbTransaction transaction,
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => EnqueueAsync(transaction, () => CreateRequest(input, configure), ct);

    public Task<EnqueueJobResponse> EnqueueAsync<TInput>(
        DbTransaction transaction,
        JobCall<TInput> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => EnqueueAsync(transaction, () => CreateRequest(job, configure), ct);

    public Task<EnqueueJobResponse> EnqueueAsync<TInput, TResult>(
        DbTransaction transaction,
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
        where TResult : notnull => EnqueueAsync(transaction, () => CreateRequest(job, configure), ct);

    private Task<EnqueueJobResponse> EnqueueAsync(DbTransaction transaction, Func<EnqueueJobRequest> create, CancellationToken ct)
    {
        var step = StepContext.RequireEnqueueTransaction(session, transaction);
        ArgumentNullException.ThrowIfNull(transaction);
        return step is not null
            ? step.SubmitAsync(() => StepContext.Snapshot(create()), (request, token) => EnqueueJobAsync(transaction, request, token), ct)
            : EnqueueJobAsync(transaction, create(), ct);
    }

    public Task<EnqueueJobsResponse> EnqueueJobsAsync(
        DbTransaction transaction,
        IReadOnlyList<EnqueueJobRequest> requests,
        CancellationToken ct = default
    )
    {
        var step = StepContext.RequireEnqueueTransaction(session, transaction);
        ArgumentNullException.ThrowIfNull(transaction);
        return step is not null ? step.SubmitAsync(Snapshot, WriteAsync, ct) : WriteAsync(requests, ct);

        Task<EnqueueJobsResponse> WriteAsync(IReadOnlyList<EnqueueJobRequest> batch, CancellationToken token) =>
            enqueueJobs.HandleAsync(new EnqueueJobsCommand(batch, transaction), token);

        IReadOnlyList<EnqueueJobRequest> Snapshot()
        {
            ArgumentNullException.ThrowIfNull(requests);
            var count = requests.Count;
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, EnqueueJobsHandler.MaxRows);
            var batch = new EnqueueJobRequest[count];
            for (var i = 0; i < batch.Length; i++)
            {
                batch[i] = StepContext.Snapshot(requests[i]);
            }
            return batch;
        }
    }

    public Task<JobOutcome> CallAsync<TInput>(
        TInput input,
        TimeSpan? timeout = null,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => JobRunAndWait.RunAsync(this, wakeup, () => CreateRequest(input, configure), timeout, ct);

    public Task<JobOutcome> CallAsync<TInput>(
        JobCall<TInput> job,
        TimeSpan? timeout = null,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull => JobRunAndWait.RunAsync(this, wakeup, () => CreateRequest(job, configure), timeout, ct);

    public Task<JobOutcome<TResult>> CallAsync<TInput, TResult>(
        JobCall<TInput, TResult> job,
        TimeSpan? timeout = null,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
        where TResult : notnull =>
        JobRunAndWait.RunAsync<TResult>(this, wakeup, routing, getJobResult, () => CreateRequest(job, configure), timeout, ct);

    public Task<GetJobIdResponse?> GetIdAsync(JobLookup job, CancellationToken ct = default) =>
        getJobId.HandleAsync(new GetJobIdQuery(job), ct);

    /// <summary>Here rather than on <see cref="IJobs"/>, which cannot read the name of the ledger the handle's ref is addressed to.</summary>
    public async Task<JobHandle?> GetHandleAsync(JobRef jobRef, CancellationToken ct = default) =>
        await GetIdAsync(jobRef, ct) is { } resolved
            ? new JobHandle(this, resolved.JobId, new JobRef(jobRef.Value, session.LedgerName), EnqueueJobAction.Deduplicated)
            : null;

    public Task<GetJobResponse?> GetAsync(JobLookup job, CancellationToken ct = default) => getJob.HandleAsync(new GetJobQuery(job), ct);

    public Task<ListJobsResponse> ListAsync(ListJobsQuery? query = null, CancellationToken ct = default) =>
        listJobs.HandleAsync(query ?? new ListJobsQuery(), ct);

    public Task<ExplainJobResponse?> ExplainAsync(JobLookup job, CancellationToken ct = default) =>
        explainJob.HandleAsync(new ExplainJobQuery(job), ct);

    public Task<GetJobLineageMapResponse?> GetLineageMapAsync(
        JobLookup job,
        GetJobLineageMapOptions? options = null,
        CancellationToken ct = default
    ) => getJobLineageMap.HandleAsync(new GetJobLineageMapQuery(job, options), ct);

    public Task<GetJobStatusResponse?> GetStatusAsync(JobLookup job, CancellationToken ct = default) =>
        getJobStatus.HandleAsync(new GetJobStatusQuery(job), ct);

    public Task<GetJobInputResponse?> GetInputAsync(JobLookup job, CancellationToken ct = default) =>
        getJobInput.HandleAsync(new GetJobInputQuery(job), ct);

    public async Task<TInput> GetInputAsync<TInput>(JobLookup job, CancellationToken ct = default)
        where TInput : notnull =>
        await getJobInput.ReadAsync(job, ct) is { } row
            ? routing.DecodeInput<TInput>(row)
            : throw new InvalidOperationException(job.NoJobMessage());

    public async Task<(bool Found, TInput? Value)> TryGetInputAsync<TInput>(JobLookup job, CancellationToken ct = default)
        where TInput : notnull
    {
        if (await getJobInput.ReadAsync(job, ct) is not { Format.IsNone: false } row)
        {
            return (false, default);
        }

        return routing.DecodeInput<TInput>(row) is { } value ? (true, value) : (false, default);
    }

    public Task<GetJobResultResponse?> GetResultAsync(JobLookup job, CancellationToken ct = default) =>
        getJobResult.HandleAsync(new GetJobResultQuery(job), ct);

    public async Task<(bool Found, TResult? Value)> TryGetResultAsync<TResult>(JobLookup job, CancellationToken ct = default) =>
        routing.TryDecodeResult<TResult>(await getJobResult.ReadAsync(job, executionNumber: null, ct));

    /// <summary>The result <paramref name="executionNumber"/> stored, or the latest execution's when null, read as <typeparamref name="TResult"/>.</summary>
    internal async Task<(bool Stored, TResult? Value)> ReadResultAsync<TResult>(
        JobLookup job,
        long? executionNumber,
        CancellationToken ct
    ) => routing.TryDecodeResult<TResult>(await getJobResult.ReadAsync(job, executionNumber, ct));

    /// <summary>
    /// The success of the job's execution <paramref name="executionNumber"/>, or of its current one when null, with the
    /// result it stored or none, beside the job as last read; no success when the job has moved on since.
    /// </summary>
    internal ValueTask<(JobOutcome<TResult>? Success, GetJobResponse? Now)> ReadSuccessAsync<TResult>(
        long jobId,
        JobRef jobRef,
        long? executionNumber,
        CancellationToken ct
    )
        where TResult : notnull => JobRunAndWait.SuccessAsync<TResult>(this, routing, getJobResult, jobId, jobRef, executionNumber, ct);

    public Task<ListJobCheckpointsResponse> ListCheckpointsAsync(ListJobCheckpointsQuery query, CancellationToken ct = default) =>
        listJobCheckpoints.HandleAsync(query, ct);

    public Task<GetJobCheckpointValueResponse?> GetCheckpointValueAsync(
        JobLookup job,
        CheckpointKind kind,
        string name,
        CancellationToken ct = default
    ) => getJobCheckpointValue.HandleAsync(new GetJobCheckpointValueQuery(job, kind, name), ct);

    public async Task<T?> GetVariableOrDefaultAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
        (await TryGetVariableAsync<T>(job, name, ct)).Value;

    public async Task<(bool Found, T? Value)> TryGetVariableAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
        await getJobVariableOrDefault.HandleAsync(new GetJobVariableOrDefaultQuery(job, name), ct)
            is { Value: { IsNone: false, IsJsonNull: false } payload }
            ? (true, routing.Decode<T>(payload))
            : (false, default);

    public async Task<T?> GetProgressOrDefaultAsync<T>(JobLookup job, CancellationToken ct = default) =>
        (await TryGetProgressAsync<T>(job, ct)).Value;

    public async Task<(bool Found, T? Value)> TryGetProgressAsync<T>(JobLookup job, CancellationToken ct = default) =>
        await getJobCheckpointValue.HandleAsync(
            new GetJobCheckpointValueQuery(job, CheckpointKind.Progress, JobContext.ProgressCheckpointName),
            ct
        )
            is { Value: { IsNone: false, IsJsonNull: false } payload }
            ? (true, routing.Decode<T>(payload))
            : (false, default);

    public async Task<T?> GetSignalValueOrDefaultAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
        (await TryGetSignalValueAsync<T>(job, name, ct)).Value;

    public async Task<(bool Found, T? Value)> TryGetSignalValueAsync<T>(JobLookup job, string name, CancellationToken ct = default) =>
        await getJobCheckpointValue.HandleAsync(
            new GetJobCheckpointValueQuery(
                job,
                CheckpointKind.Signal,
                NameSyntax.CanonicalizeDataName(name, nameof(name), NameSyntax.ExtendedMaxLength, reserveSystem: true)
            ),
            ct
        )
            is { Value: { IsNone: false, IsJsonNull: false } payload }
            ? (true, routing.Decode<T>(payload))
            : (false, default);

    public async Task<TResult?> GetStepResultOrDefaultAsync<TResult>(JobLookup job, string name, CancellationToken ct = default) =>
        (await TryGetStepResultAsync<TResult>(job, name, ct)).Value;

    public async Task<(bool Found, TResult? Value)> TryGetStepResultAsync<TResult>(
        JobLookup job,
        string name,
        CancellationToken ct = default
    ) =>
        await getJobStepResultOrDefault.HandleAsync(new GetJobStepResultOrDefaultQuery(job, name), ct)
            is { Value: { IsNone: false, IsJsonNull: false } payload }
            ? (true, routing.Decode<TResult>(payload))
            : (false, default);

    public Task<ListJobStepsResponse> ListStepsAsync(ListJobStepsQuery query, CancellationToken ct = default) =>
        listJobSteps.HandleAsync(query, ct);

    IJobs IJobs.As(string? actor) => As(actor);

    public IJobs For(string ledgerName) => peers.Jobs(ledgerName).As(Actor);

    public Task<CancelJobResponse> CancelAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    ) => cancelJob.HandleAsync(new CancelJobCommand(job, reasonMessage, Actor, expectedVersion), ct);

    public Task<PauseJobResponse> PauseAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    ) => pauseJob.HandleAsync(new PauseJobCommand(job, reasonMessage, Actor, expectedVersion), ct);

    public Task<ResumeJobResponse> ResumeAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    ) => resumeJob.HandleAsync(new ResumeJobCommand(job, reasonMessage, Actor, expectedVersion), ct);

    public Task<RestartJobResponse> RestartAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    ) => restartJob.HandleAsync(new RestartJobCommand(job, reasonMessage, Actor, expectedVersion), ct);

    public Task<RescheduleJobResponse> RescheduleAsync(
        JobLookup job,
        DateTimeOffset? nextRunAtUtc = null,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    ) => rescheduleJob.HandleAsync(new RescheduleJobCommand(job, nextRunAtUtc?.UtcDateTime, reasonMessage, Actor, expectedVersion), ct);

    public Task<ReprioritizeJobResponse> ReprioritizeAsync(
        JobLookup job,
        JobPriority priority,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    ) => reprioritizeJob.HandleAsync(new ReprioritizeJobCommand(job, priority, reasonMessage, Actor, expectedVersion), ct);

    public Task<UpdateJobInputResponse> UpdateInputAsync(
        JobLookup job,
        JobPayload input,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    ) => updateJobInput.HandleAsync(new UpdateJobInputCommand(job, input, reasonMessage, Actor, expectedVersion), ct);

    public Task<RaiseJobSignalResponse> RaiseSignalAsync<T>(JobLookup job, string name, T value, CancellationToken ct = default) =>
        RaiseSignalAsync(job, name, routing.Json(value), ct);

    public Task<RaiseJobSignalResponse> RaiseSignalAsync(JobLookup job, string name, JobPayload value, CancellationToken ct = default) =>
        raiseJobSignal.HandleAsync(new RaiseJobSignalCommand(job, name, value, Actor), ct);

    public Task<ClearJobSignalResponse> ClearSignalAsync(JobLookup job, string name, CancellationToken ct = default) =>
        clearJobSignal.HandleAsync(new ClearJobSignalCommand(job, name, Actor), ct);

    public ISchedules Schedules => schedules.As(Actor);

    public ICalendars Calendars => calendars.As(Actor);

    public IDefinitions Definitions => definitions.As(Actor);

    public IWorkers Workers => workers;

    public IAlerts Alerts => alerts.As(Actor);

    public ITenants Tenants => tenants.As(Actor);

    public INamespaces Namespaces => namespaces.As(Actor);

    public ITags Tags => tags;

    ISequences IJobs.Sequences => sequences;

    internal SequencesOperations Sequences => sequences;

    /// <summary>The session of the ledger these operations write to: one for each ledger a host reaches.</summary>
    internal IDbSession Session => session;

    public IOutbox Outbox => outbox.As(Actor);

    ILedger IJobs.Ledger => ledger;

    internal LedgerOperations Ledger => ledger;

    public DbProvider? Provider => provider?.Provider;

    /// <summary>
    /// Cancels the non-terminal descendants of a job its own handler cancelled, stamped as an ancestor's cancellation by
    /// the system actor. Wakes every worker namespace once if a cancel promoted a lane member.
    /// </summary>
    internal Task CancelDescendantsAsync(long jobId, CancellationToken ct) =>
        cancelJob.CancelDescendantsAsync(jobId, CancelJobHandler.ParentCancelled, ct);

    /// <summary>
    /// Cancels a job and then its descendants under one input, waking every worker namespace once if any cancel
    /// promoted a lane member: a parent abandoning a child whose bounded wait expired, and only while
    /// <paramref name="parent"/> holds the parent.
    /// </summary>
    internal Task CancelTreeAsync(long rootJobId, JobControlInput input, ExecutionFence parent, CancellationToken ct) =>
        cancelJob.CancelTreeAsync(rootJobId, input, parent, ct);

    /// <summary>
    /// Clears a job's durable step and checkpoint state ahead of a fresh attempt, behind <c>ctx.ResetStateAsync</c>, while
    /// <paramref name="fence"/> holds the job, and answers the job's reset count after it.
    /// </summary>
    internal Task<ResetJobStateResponse> ResetJobStateAsync(ExecutionFence fence, CancellationToken ct) =>
        resetJobState.HandleAsync(new ResetJobStateCommand(fence), ct);

    /// <summary>
    /// Enqueues a child from its parent's running handler, and only while <paramref name="parent"/> holds the parent, so
    /// an attempt that lost the parent starts no child.
    /// </summary>
    internal Task<EnqueueJobResponse> EnqueueChildAsync<TInput>(
        TInput input,
        JobEnqueueOptions options,
        ExecutionFence parent,
        CancellationToken ct
    )
        where TInput : notnull => EnqueueChildAsync(routing.FromInput(input, options), parent, ct);

    /// <summary>A child enqueue of a generated call, by the job the call names, under its parent's fence like the typed one.</summary>
    internal Task<EnqueueJobResponse> EnqueueChildAsync<TInput>(
        JobRoute route,
        TInput input,
        JobEnqueueOptions options,
        ExecutionFence parent,
        CancellationToken ct
    )
        where TInput : notnull => EnqueueChildAsync(routing.FromContract(route, input, options), parent, ct);

    /// <summary>A child enqueue of an explicit route, under its parent's fence like the typed one.</summary>
    internal Task<EnqueueJobResponse> EnqueueChildAsync(EnqueueJobRequest request, ExecutionFence parent, CancellationToken ct) =>
        enqueueJob.HandleAsync(new EnqueueJobCommand(request, ParentFence: parent), ct);

    /// <summary>Maximum payload bytes accepted in a single <c>enqueue_jobs</c> batch.</summary>
    internal const int MaxBatchRows = EnqueueJobsHandler.MaxRows;
    internal const long MaxBatchPayloadBytes = EnqueueJobsHandler.MaxPayloadBytes;

    /// <summary>Builds a child enqueue request from a typed input or generated call without executing it.</summary>
    internal EnqueueJobRequest BuildChildRequest<TInput>(TInput input, JobEnqueueOptions options)
        where TInput : notnull => routing.FromInput(input, options);

    /// <summary>
    /// Enqueues a batch of children from their parent's running handler in one fenced statement, so an attempt that
    /// lost the parent starts none of them.
    /// </summary>
    internal Task<EnqueueJobsResponse> EnqueueJobsAsync(
        IReadOnlyList<EnqueueJobRequest> requests,
        ExecutionFence parent,
        CancellationToken ct
    ) => enqueueJobs.HandleAsync(new EnqueueJobsCommand(requests, ParentFence: parent), ct);

    /// <summary>The batch enqueue under the ref given at each request's position instead of a fresh one.</summary>
    internal Task<EnqueueJobsResponse> EnqueueJobsAsync(
        IReadOnlyList<EnqueueJobRequest> requests,
        IReadOnlyList<Guid> jobRefs,
        CancellationToken ct
    ) => enqueueJobs.HandleAsync(new EnqueueJobsCommand(requests, JobRefs: jobRefs), ct);

    internal Task<ListJobsByRefResponse> ListJobsByRefAsync(IReadOnlyList<Guid> jobRefs, CancellationToken ct) =>
        listJobsByRef.HandleAsync(new ListJobsByRefQuery(jobRefs), ct);

    /// <summary>
    /// The results the executions stored, read as <typeparamref name="TResult"/> and keyed by job id. An execution whose
    /// result the read does not answer, or decodes to no value, is absent.
    /// </summary>
    internal async Task<IReadOnlyDictionary<long, TResult>> ListJobResultsAsync<TResult>(
        IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
        CancellationToken ct
    )
        where TResult : notnull
    {
        var stored = (await listJobResults.HandleAsync(new ListJobResultsQuery(executions), ct)).Results;
        var results = new Dictionary<long, TResult>(stored.Count);
        foreach (var result in stored)
        {
            if (routing.TryDecodeResult<TResult>(result.JobNamespace, result.JobName, result.FormatId, result.Data) is (true, { } value))
            {
                results[result.JobId] = value;
            }
        }
        return results;
    }

    private async Task<JobHandle<TResult>> HandleAsync<TResult>(EnqueueJobRequest request, CancellationToken ct)
        where TResult : notnull
    {
        var enqueued = await EnqueueAsync(request, ct);
        return new JobHandle<TResult>(this, enqueued.JobId, enqueued.JobRef, enqueued.Action);
    }

    private static JobEnqueueOptions? Options(Action<JobEnqueueOptionsBuilder>? configure)
    {
        if (configure is null)
        {
            return null;
        }
        var builder = new JobEnqueueOptionsBuilder();
        configure(builder);
        return builder.Build();
    }
}
