using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Acta;

/// <summary>
/// The one interface an application takes from the container: enqueue (single and batch), the job reads and list, the lifecycle and
/// signal control verbs, and every other group as a property. No alert is raised outside a handler: they come from <c>ctx.AlertAsync</c>
/// and the automatic failure alerts. The job control verbs take an optional expectedVersion where the catalog controls require one: each
/// is a status-conditional transition an operator fires by hand against a moving job, and a required token on a row that changes every
/// few seconds would turn "pause it" into a retry loop. Null writes unconditionally, serialized and audited; a caller passing
/// <see cref="GetJobResponse.Version"/> gets <see cref="ControlAction.VersionConflict"/>, not a lost update.
/// </summary>
public interface IJobs
{
    /// <summary>
    /// Enqueue one Job for asynchronous execution. Resolves <c>(JobNamespace, JobName)</c> from <paramref name="request"/>
    /// against the registered runtime and returns a <see cref="JobHandle"/> to follow the job: the internal <c>JobId</c>,
    /// the public <c>JobRef</c>, and the coarse <see cref="EnqueueJobAction"/> (<c>Inserted</c>, or <c>Deduplicated</c>
    /// when an existing row matched <see cref="EnqueueJobRequest.IdempotencyKey"/>).
    /// </summary>
    [OverloadResolutionPriority(1)]
    Task<JobHandle> EnqueueAsync(EnqueueJobRequest request, CancellationToken ct = default);

    /// <summary>
    /// Typed enqueue: <c>jobs.EnqueueAsync(input, o =&gt; o.IdempotencyKey("final-key"))</c>. Resolves
    /// <typeparamref name="TInput"/> to the one job that takes it (namespace, name, payload format) among the generated
    /// manifests the process has loaded, serializes <paramref name="input"/>, and enqueues. Returns a <see cref="JobHandle"/>
    /// to follow the job; it converts implicitly to <see cref="JobLookup"/> for the read and control verbs. Throws when no
    /// job takes the input type or several do (set <c>o.JobNamespace(...)</c>, or enqueue the job's generated call).
    /// </summary>
    Task<JobHandle> EnqueueAsync<TInput>(TInput input, Action<JobEnqueueOptionsBuilder>? configure = null, CancellationToken ct = default)
        where TInput : notnull;

    /// <summary>
    /// Typed enqueue-and-wait without a result. Enqueues <paramref name="input"/>, then waits up to
    /// <paramref name="timeout"/> (30 seconds when null) for a terminal state. The returned <see cref="JobOutcome"/>
    /// reports success, failure, cancellation, or timeout and is returned, never thrown (call
    /// <see cref="JobOutcome.ThrowIfFailed"/> for the throwing path). A wait timeout stops only the caller; the Job
    /// keeps running on its worker.
    /// </summary>
    Task<JobOutcome> CallAsync<TInput>(
        TInput input,
        TimeSpan? timeout = null,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull;

    /// <summary>
    /// Enqueue a generated call: <c>jobs.EnqueueAsync(ShippingJobs.ShipOrder(order))</c>. The call carries its job's
    /// route, the namespace its manifest declares, the job name and the input format, so nothing is inferred from the
    /// input's type and nothing needs registering. <c>o.JobNamespace(...)</c> sends it to the same-named job there.
    /// </summary>
    Task<JobHandle> EnqueueAsync<TInput>(
        JobCall<TInput> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull;

    /// <summary>
    /// Enqueue a generated call of a job that returns a result. The <see cref="JobHandle{TResult}"/> waits for and reads
    /// the result as <typeparamref name="TResult"/>, the job's own result type.
    /// </summary>
    Task<JobHandle<TResult>> EnqueueAsync<TInput, TResult>(
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
        where TResult : notnull;

    /// <summary>
    /// Wait for the job to reach a terminal state, up to <paramref name="timeout"/>
    /// (30 seconds when null). The outcome reports success, failure, cancellation, or timeout and is returned, never
    /// thrown; a timeout or a cancelled <paramref name="ct"/> stops the wait, never the job. Throws when no job matches,
    /// which includes a job enqueued in a transaction that has not committed.
    /// </summary>
    Task<JobOutcome> WaitAsync(JobLookup job, TimeSpan? timeout = null, CancellationToken ct = default);

    /// <summary>
    /// <see cref="WaitAsync(JobLookup, TimeSpan?, CancellationToken)"/>, and on success the result stored by the execution the
    /// wait saw succeed, read as <typeparamref name="TResult"/>; a success that stored none answers with no value. A job whose
    /// definition, as this process registers it, produces a result other than <typeparamref name="TResult"/> throws, whatever
    /// its outcome; a job of a definition this process does not register is decoded without that check.
    /// </summary>
    Task<JobOutcome<TResult>> WaitAsync<TResult>(JobLookup job, TimeSpan? timeout = null, CancellationToken ct = default)
        where TResult : notnull;

    /// <summary>
    /// A <see cref="JobHandle"/> on <paramref name="jobRef"/>, for following in one request or process a job another
    /// enqueued, or null when no job matches. Resolves the id once, so each of the handle's calls is one round trip; its
    /// <see cref="EnqueueJobResponse.Action"/> is <see cref="EnqueueJobAction.Deduplicated"/>, since the job already existed,
    /// and its ref is the job's as this ledger prints it, addressed on a named ledger whichever form was given.
    /// </summary>
    async Task<JobHandle?> GetHandleAsync(JobRef jobRef, CancellationToken ct = default) =>
        await GetIdAsync(jobRef, ct) is { } resolved ? new JobHandle(this, resolved.JobId, jobRef, EnqueueJobAction.Deduplicated) : null;

    /// <summary>
    /// <see cref="GetHandleAsync(JobRef, CancellationToken)"/> for a job that returns a result: the handle's wait and
    /// result read answer <typeparamref name="TResult"/> without naming it again. The result type is checked when a
    /// read decodes a result, not here.
    /// </summary>
    async Task<JobHandle<TResult>?> GetHandleAsync<TResult>(JobRef jobRef, CancellationToken ct = default)
        where TResult : notnull =>
        await GetHandleAsync(jobRef, ct) is { } handle ? new JobHandle<TResult>(this, handle.JobId, handle.JobRef, handle.Action) : null;

    /// <summary>
    /// Enqueue-and-wait for a generated call; same waiting semantics as the typed
    /// <see cref="CallAsync{TInput}(TInput, TimeSpan?, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>, with the
    /// job named rather than inferred.
    /// </summary>
    Task<JobOutcome> CallAsync<TInput>(
        JobCall<TInput> job,
        TimeSpan? timeout = null,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull;

    /// <summary>
    /// Enqueue-and-wait for a generated call of a job that returns a result, read as <typeparamref name="TResult"/> on success.
    /// </summary>
    Task<JobOutcome<TResult>> CallAsync<TInput, TResult>(
        JobCall<TInput, TResult> job,
        TimeSpan? timeout = null,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
        where TResult : notnull;

    /// <summary>
    /// The request a typed enqueue of <paramref name="input"/> writes, for a batch or any other call that takes a request:
    /// <c>orders.Select(order =&gt; jobs.CreateRequest(new ShipOrder(order.Id), o =&gt;
    /// o.IdempotencyKey($"ship-order:{order.Id}")))</c>. It finds the job and serializes the input as the typed enqueue does,
    /// throwing where that would, and runs <paramref name="configure"/> once, with no database call. The request names no ledger
    /// and no transaction: the call that enqueues it brings them and makes every check against the database, and a delay counts
    /// from that call. A <c>byte[]</c> input is held, not copied, so it must not change while the request is in use.
    /// </summary>
    EnqueueJobRequest CreateRequest<TInput>(TInput input, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull;

    /// <summary>
    /// The request for a generated call, by the job it names, one that takes no input included:
    /// <c>jobs.CreateRequest(ShippingJobs.CloseDay())</c>.
    /// </summary>
    EnqueueJobRequest CreateRequest<TInput>(JobCall<TInput> job, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull;

    /// <summary>
    /// The request for a generated call of a job that returns a result. The request does not carry
    /// <typeparamref name="TResult"/>, so a wait for the result names it: <see cref="WaitAsync{TResult}"/>.
    /// </summary>
    EnqueueJobRequest CreateRequest<TInput, TResult>(JobCall<TInput, TResult> job, Action<JobEnqueueOptionsBuilder>? configure = null)
        where TInput : notnull
        where TResult : notnull;

    /// <summary>
    /// Batched enqueue. One round-trip writes every <paramref name="requests"/> row and answers each in
    /// <see cref="EnqueueJobsResponse.Jobs"/>, positionally aligned, so <c>Jobs[i]</c> corresponds to <c>requests[i]</c>.
    /// Each carries the internal <c>JobId</c>, the public <c>JobRef</c>, and the coarse <see cref="EnqueueJobAction"/>.
    /// <see cref="CreateRequest{TInput}(TInput, Action{JobEnqueueOptionsBuilder})"/> makes a request from a typed input.
    /// </summary>
    Task<EnqueueJobsResponse> EnqueueJobsAsync(IReadOnlyList<EnqueueJobRequest> requests, CancellationToken ct = default);

    /// <summary>
    /// Transactional twin of <see cref="EnqueueAsync(EnqueueJobRequest, CancellationToken)"/>, sharing the caller's open
    /// <paramref name="transaction"/> and commit. Roll back your whole transaction on any exception.
    /// Acta neither retries your transaction nor wakes a worker for it. In a step's flow, passing its transaction
    /// queues the call and wakes a worker after commit for its own ledger only. A peer runs where the transaction is.
    /// The receipt is provisional until commit. SQLite can reuse a rolled-back id.
    /// No handle and no transactional <c>CallAsync</c>: the job is invisible until commit.
    /// </summary>
    [OverloadResolutionPriority(1)]
    Task<EnqueueJobResponse> EnqueueAsync(DbTransaction transaction, EnqueueJobRequest request, CancellationToken ct = default);

    /// <summary>
    /// Transactional twin of <see cref="EnqueueAsync{TInput}(TInput, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>.
    /// </summary>
    Task<EnqueueJobResponse> EnqueueAsync<TInput>(
        DbTransaction transaction,
        TInput input,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull;

    /// <summary>
    /// Transactional twin of the call enqueue
    /// (<see cref="EnqueueAsync{TInput}(JobCall{TInput}, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>).
    /// </summary>
    Task<EnqueueJobResponse> EnqueueAsync<TInput>(
        DbTransaction transaction,
        JobCall<TInput> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull;

    /// <summary>
    /// Transactional twin of the result-bearing call enqueue
    /// (<see cref="EnqueueAsync{TInput, TResult}(JobCall{TInput, TResult}, Action{JobEnqueueOptionsBuilder}, CancellationToken)"/>);
    /// the result type is checked as there.
    /// </summary>
    Task<EnqueueJobResponse> EnqueueAsync<TInput, TResult>(
        DbTransaction transaction,
        JobCall<TInput, TResult> job,
        Action<JobEnqueueOptionsBuilder>? configure = null,
        CancellationToken ct = default
    )
        where TInput : notnull
        where TResult : notnull;

    /// <summary>
    /// Transactional twin of <see cref="EnqueueJobsAsync(IReadOnlyList{EnqueueJobRequest}, CancellationToken)"/>:
    /// the whole batch inserts through <paramref name="transaction"/> atomically. In a step's flow, passing its
    /// transaction queues the batch. The step wakes a worker after commit for its own ledger only, never a peer.
    /// </summary>
    Task<EnqueueJobsResponse> EnqueueJobsAsync(
        DbTransaction transaction,
        IReadOnlyList<EnqueueJobRequest> requests,
        CancellationToken ct = default
    );

    /// <summary>
    /// Resolve <paramref name="job"/> to the internal <c>JobId</c> in <see cref="GetJobIdResponse"/>, or <c>null</c> when no row
    /// matches. A <see cref="JobLookupKind.JobId"/> lookup returns the id directly with no DB
    /// round-trip; a <see cref="JobLookupKind.JobRef"/> lookup resolves over the unique
    /// <c>job_ref</c> index; a <see cref="JobLookupKind.IdempotencyKey"/> lookup matches root jobs only
    /// (<c>parent_job_id IS NULL</c>); a <see cref="JobLookupKind.Permanent"/> lookup matches the one permanent job of a
    /// definition. Pin the returned id and reuse it across polls and mutations.
    /// </summary>
    Task<GetJobIdResponse?> GetIdAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// Read the full <see cref="GetJobResponse"/> for the job.
    /// Returns <c>null</c> when no row matches. Resolves the lookup to a
    /// <c>JobId</c> first; pin the resolved id when polling.
    /// </summary>
    Task<GetJobResponse?> GetAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>List jobs newest first, optionally filtered by namespace, status, definition, tenant, correlation id, or tags.</summary>
    Task<ListJobsResponse> ListAsync(ListJobsQuery? query = null, CancellationToken ct = default);

    /// <summary>
    /// Explain the durable state of the job in plain English:
    /// its status and what it means, the signal or timer it waits on, which steps ran, its execution
    /// lease and the owning worker's liveness, what crash recovery will do, and the operator's
    /// next move. Returns <c>null</c> when no row matches. Composed from the same durable rows an
    /// operator could read directly - SQL is the operational interface. Resolves the lookup to a
    /// <c>JobId</c> first; pin the resolved id when polling.
    /// </summary>
    Task<ExplainJobResponse?> ExplainAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// Read a compact lineage map for the job: its nearest ancestors toward the lineage
    /// root, the job itself with its newest steps and the durable wait it is blocked on, and its direct children (capped at
    /// <see cref="GetJobLineageMapOptions.ChildLimit"/>), each set saying when it was cut. Returns <c>null</c> when no row
    /// matches. V1 is shallow: ancestors are context only and children are not expanded recursively. On SQL Server it
    /// reads without locks, so it never waits and can show an uncommitted child.
    /// Resolves the lookup to a <c>JobId</c> first; pin the resolved id when polling.
    /// </summary>
    Task<GetJobLineageMapResponse?> GetLineageMapAsync(
        JobLookup job,
        GetJobLineageMapOptions? options = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Cheap status probe. Returns the current <see cref="JobStatus"/> in <see cref="GetJobStatusResponse"/> for the job,
    /// or <c>null</c> when no row matches. Resolves the lookup to a <c>JobId</c> first; pin the resolved id when polling.
    /// </summary>
    Task<GetJobStatusResponse?> GetStatusAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// Fetch the stored input payload the job was enqueued with,
    /// or <c>null</c> when no row matches or the job carries no input (a no-input job). Non-blocking
    /// point-in-time read: it does not wait for completion and reflects any <see cref="UpdateInputAsync"/>
    /// update already applied.
    /// </summary>
    Task<GetJobInputResponse?> GetInputAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// The job's stored input, as enqueued or last updated, read as <typeparamref name="TInput"/> through the serializer
    /// of its own format: <c>var order = await jobs.GetInputAsync&lt;ShipOrder&gt;(jobRef, ct)</c>. Throws
    /// <see cref="InvalidOperationException"/>, naming the job, when no job matches, when it carries no input, and when this
    /// process registers its definition with an input type other than <typeparamref name="TInput"/>; a definition it does
    /// not register is decoded without that check. Non-blocking point-in-time read.
    /// </summary>
    Task<TInput> GetInputAsync<TInput>(JobLookup job, CancellationToken ct = default)
        where TInput : notnull;

    /// <summary>
    /// The job's stored input read as <typeparamref name="TInput"/> through the serializer of its own format, and whether
    /// it exists: <c>Found</c> is false when no job matches or the job carries no input. Non-blocking point-in-time read.
    /// Throws when this process registers the job's definition with an input type other than <typeparamref name="TInput"/>.
    /// </summary>
    Task<(bool Found, TInput? Value)> TryGetInputAsync<TInput>(JobLookup job, CancellationToken ct = default)
        where TInput : notnull;

    /// <summary>
    /// Fetch the result payload the job stored, or <c>null</c> when it
    /// holds none (still running, failed, restarted, or a handler that declares no result or returned null). A job keeps one result: a
    /// recurring job's successful occurrence replaces the last one, and every claim and restart clears it.
    /// Non-blocking point-in-time read: it does not wait for completion. To await the answer, use
    /// <see cref="WaitAsync{TResult}"/>.
    /// </summary>
    Task<GetJobResultResponse?> GetResultAsync(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// One page of the durable checkpoints (variables, signals, sleep timers, progress, children's
    /// outcomes) recorded for <see cref="ListJobCheckpointsQuery.Job"/>, by kind, then name. A job with no checkpoints, or no
    /// job at all, answers an empty page. Non-blocking point-in-time read.
    /// </summary>
    Task<ListJobCheckpointsResponse> ListCheckpointsAsync(ListJobCheckpointsQuery query, CancellationToken ct = default);

    /// <summary>
    /// The value one checkpoint of the job holds, by the kind and the name <see cref="ListCheckpointsAsync"/> lists it under,
    /// in the format it was stored in: a variable, a raised signal's value, progress, or a child's outcome. Answers
    /// <c>null</c> when no job matches, when the job has no such checkpoint, and when the checkpoint holds no value. The
    /// name is the one the list shows, <c>sys.</c> names included, and the scheduler's firing record is not reachable, as
    /// the list leaves it out. Non-blocking point-in-time read.
    /// </summary>
    Task<GetJobCheckpointValueResponse?> GetCheckpointValueAsync(
        JobLookup job,
        CheckpointKind kind,
        string name,
        CancellationToken ct = default
    );

    /// <summary>
    /// The variable the job's handler stored under <paramref name="name"/>, read as <typeparamref name="T"/> the way
    /// <c>ctx.GetVariableOrDefaultAsync</c> reads it: <c>await jobs.GetVariableOrDefaultAsync&lt;Stage&gt;(jobRef, "stage", ct)</c>.
    /// Answers <c>default</c> when the variable is not set or no job matches, so read <c>int?</c> to tell a stored 0 from
    /// none. The name is canonicalized as inside the job, and a malformed name or one under <c>sys.</c> throws
    /// <see cref="ArgumentException"/>. Non-blocking point-in-time read.
    /// </summary>
    Task<T?> GetVariableOrDefaultAsync<T>(JobLookup job, string name, CancellationToken ct = default);

    /// <summary>
    /// The variable the job's handler stored under <paramref name="name"/>, read as <typeparamref name="T"/>, and whether
    /// it exists: <c>Found</c> tells a stored zero or false from an absent variable or missing job. Canonicalizes the name
    /// as inside the job; a malformed name or one under <c>sys.</c> throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<(bool Found, T? Value)> TryGetVariableAsync<T>(JobLookup job, string name, CancellationToken ct = default);

    /// <summary>
    /// The progress the job's handler last reported with <c>ctx.SetProgressAsync</c>, read as <typeparamref name="T"/>,
    /// while the job runs or after it: <c>await jobs.GetProgressOrDefaultAsync&lt;int&gt;(jobRef, ct)</c>. Answers
    /// <c>default</c> when no progress is stored or no job matches; <c>TryGetProgressAsync</c> tells a reported 0 from none.
    /// Non-blocking point-in-time read.
    /// </summary>
    Task<T?> GetProgressOrDefaultAsync<T>(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// The progress the job's handler last reported with <c>ctx.SetProgressAsync</c>, read as <typeparamref name="T"/>,
    /// and whether any is stored: <c>Found</c> tells a reported zero or false from no progress or a missing job.
    /// </summary>
    Task<(bool Found, T? Value)> TryGetProgressAsync<T>(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// The value the job's signal <paramref name="name"/> was raised with, read as <typeparamref name="T"/> the way
    /// <c>ctx.WaitSignalAsync&lt;T&gt;</c> reads it: <c>await jobs.GetSignalValueOrDefaultAsync&lt;Decision&gt;(jobRef, "approved", ct)</c>.
    /// Answers <c>default</c> when the signal is not raised, was raised without a value, or no job matches, so read
    /// <c>int?</c> to tell a raised 0 from none. The name is canonicalized as a raise's is, and a malformed name or one
    /// under <c>sys.</c> throws <see cref="ArgumentException"/>. Non-blocking point-in-time read.
    /// </summary>
    Task<T?> GetSignalValueOrDefaultAsync<T>(JobLookup job, string name, CancellationToken ct = default);

    /// <summary>
    /// The value the job's signal <paramref name="name"/> was raised with, read as <typeparamref name="T"/>, and whether
    /// it holds one: <c>Found</c> tells a raised zero or false from a signal that is not raised, one raised without a
    /// value, and a missing job. Canonicalizes the name as a raise does; a malformed name or one under <c>sys.</c> throws
    /// <see cref="ArgumentException"/>.
    /// </summary>
    Task<(bool Found, T? Value)> TryGetSignalValueAsync<T>(JobLookup job, string name, CancellationToken ct = default);

    /// <summary>
    /// The result the job's step <paramref name="name"/> recorded, read as <typeparamref name="TResult"/> the way the step's replay
    /// reads it: <c>await jobs.GetStepResultOrDefaultAsync&lt;Receipt&gt;(jobRef, "charge-card", ct)</c>. Answers
    /// <c>default</c> until the step has succeeded with a result, and when no job matches, so read <c>int?</c> to tell a
    /// recorded 0 from none. The name is canonicalized as inside the job, and a malformed name or one under <c>sys.</c>
    /// throws <see cref="ArgumentException"/>. Non-blocking point-in-time read.
    /// </summary>
    Task<TResult?> GetStepResultOrDefaultAsync<TResult>(JobLookup job, string name, CancellationToken ct = default);

    /// <summary>
    /// The result the job's step <paramref name="name"/> recorded, read as <typeparamref name="TResult"/>, and whether one
    /// is stored: <c>Found</c> is true once the step succeeded with a result, telling a stored zero or false from absent.
    /// Canonicalizes the name as inside the job; a malformed name or one under <c>sys.</c> throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<(bool Found, TResult? Value)> TryGetStepResultAsync<TResult>(JobLookup job, string name, CancellationToken ct = default);

    /// <summary>
    /// One page of the steps recorded for <see cref="ListJobStepsQuery.Job"/>, most recently started first (two that
    /// started in the same millisecond come by name, not run order): name, status, and the failure that ended an
    /// at-most-once step. A job with no steps, or no job at all, answers an empty page. Non-blocking point-in-time read.
    /// </summary>
    Task<ListJobStepsResponse> ListStepsAsync(ListJobStepsQuery query, CancellationToken ct = default);

    /// <summary>
    /// The job's stored result read as <typeparamref name="TResult"/>, for a caller that expects one. Throws
    /// <see cref="InvalidOperationException"/>, naming the job and its status, when the job has stored none or no job
    /// matches; <see cref="TryGetResultAsync{TResult}"/> reads a result that may not exist, and states the rest.
    /// It reads and does not wait: <see cref="WaitAsync{TResult}"/> follows a job to its result.
    /// </summary>
    async Task<TResult> GetResultAsync<TResult>(JobLookup job, CancellationToken ct = default)
        where TResult : notnull
    {
        var (found, value) = await TryGetResultAsync<TResult>(job, ct);
        if (found)
        {
            return value!;
        }

        // Read only to say why: the job's status, or that no job matches.
        throw new InvalidOperationException(
            await GetAsync(job, ct) is { } snapshot
                ? $"Job {snapshot.JobRef.Bare} ('{snapshot.JobName}') is {snapshot.Status} and has no result. "
                    + "TryGetResultAsync reads a result that may not exist."
                : job.NoJobMessage()
        );
    }

    /// <summary>
    /// The job's stored result read as <typeparamref name="TResult"/> through the registered serializer, and whether it
    /// has one: <c>Found</c> is false, with a default <c>Value</c>, until the job has produced a result or when no job
    /// matches, so a stored zero or false is told from none. Non-blocking (does not wait for completion). Throws, rather
    /// than decoding, when this process registers the job's definition with a result type other than
    /// <typeparamref name="TResult"/>; a definition it does not register is decoded without that check.
    /// </summary>
    Task<(bool Found, TResult? Value)> TryGetResultAsync<TResult>(JobLookup job, CancellationToken ct = default);

    /// <summary>
    /// These operations as <paramref name="actor"/>, the operator's identity, such as the authenticated principal's name:
    /// every control verb called on the answer, on its groups (<see cref="Schedules"/>, <see cref="Tenants"/> and the
    /// rest) and on a handle it gives out records that operator on its event. This object is left as it was, so the
    /// <see cref="IJobs"/> an application injects records no operator. The name is cut to 128 characters, a blank one
    /// records none, and one that holds a control character is refused. Acta's HTTP routes and CLI call their control
    /// verbs on the answer, so an implementation of its own answers an object that keeps what it adds.
    /// </summary>
    IJobs As(string? actor);

    /// <summary>
    /// The same operations on another ledger, one this host gave to <see cref="IActaBuilder.AddLedger"/> with a provider
    /// as <paramref name="ledgerName"/>: a name given a URL alone throws <see cref="InvalidOperationException"/>, any
    /// other, the host's own included, <see cref="ArgumentException"/>. The answer keeps this object's operator, and
    /// its refs and handles are that ledger's. The first call that connects checks that this build reads the peer's
    /// schema and that its ledger answers to the name, and throws when either fails; a call on a transaction of your
    /// own is not checked. An enqueue through a peer wakes none of its workers, which find the job at their next poll.
    /// </summary>
    IJobs For(string ledgerName);

    /// <summary>
    /// Cancel the job: any non-terminal status moves to <c>Cancelled</c>, and the cancel cascades
    /// to its non-terminal descendants (event reason <c>parent-cancelled</c>), running to the end when <paramref name="ct"/> stops the
    /// wait for it. <paramref name="reasonMessage"/> is the message of the job.cancelled event, written at every recording level (a
    /// descendant's only at Audit). A Cancelled job is <see cref="ControlAction.AlreadyInState"/> and left as it is, its descendants walked again;
    /// a Succeeded or Failed job is <see cref="ControlAction.Rejected"/>; a missing job is <see cref="ControlAction.NotFound"/>. A handler
    /// that is running learns of it at its worker's next heartbeat, or sooner at its next durable write, which is refused.
    /// </summary>
    Task<CancelJobResponse> CancelAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Pause the job: a job at or before <c>Ready</c> moves to <c>Paused</c>.
    /// <paramref name="reasonMessage"/> is the audit event's message. A Paused job is
    /// <see cref="ControlAction.AlreadyInState"/> and is left as it is; a running or terminal job is
    /// <see cref="ControlAction.Rejected"/>. <see cref="ResumeAsync"/> is the way out: back to <c>Ready</c> at its kept next run
    /// (now if it was waiting), while <see cref="RescheduleAsync"/> re-arms it at a new instant.
    /// </summary>
    Task<PauseJobResponse> PauseAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Resume the job: a <c>Paused</c> job moves to <c>Ready</c> at the next run time it
    /// kept, or now when that has passed or the job was paused while <c>Suspended</c> on a signal or child wait, so its handler
    /// sees a signal raised meanwhile or suspends again until the wait's timeout. A paused permanent job with no firing
    /// outstanding returns to <c>Idle</c>; <see cref="RescheduleAsync"/> with no instant runs a job now. <paramref name="reasonMessage"/>
    /// is the audit event's message. A non-paused job is <see cref="ControlAction.Rejected"/>.
    /// </summary>
    Task<ResumeJobResponse> ResumeAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Restart the job: any status except <c>Executing</c> moves to <c>Ready</c>
    /// to run now, with the failure budget reset, the retention deadline cleared, and the attempt counter unchanged; a
    /// permanent job returns to <c>Idle</c>, and is rejected while a firing is outstanding. Succeeded steps are kept and
    /// failed ones cleared, so a failed at-most-once body runs again: reconcile it first. <paramref name="reasonMessage"/>
    /// goes on the audit event. A laned job restarts in place under its lane's lock, Blocked
    /// while another member runs or an older one is unfinished, then runs first, since promotion takes the lowest id.
    /// </summary>
    Task<RestartJobResponse> RestartAsync(
        JobLookup job,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Move the job's next-run instant to <paramref name="nextRunAtUtc"/>, or to
    /// now when null: the job page's "run now". Applies to Paused/Suspended/Ready rows (a paused or suspended row is
    /// re-armed Ready so the new instant actually fires); an in-flight or terminal row is rejected. An <c>Idle</c>
    /// permanent job, or a Paused one with no firing outstanding, takes a manual firing at the instant, as a schedule
    /// trigger admits one, and returns to <c>Idle</c> when it settles; a retired definition's permanent job is rejected. Audited as
    /// job.rescheduled with <paramref name="reasonMessage"/>.
    /// </summary>
    Task<RescheduleJobResponse> RescheduleAsync(
        JobLookup job,
        DateTimeOffset? nextRunAtUtc = null,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Change the claim priority of the job: any non-terminal
    /// row (including in-flight) accepts <paramref name="priority"/>, which affects only its next
    /// claim; status and cursor are unchanged. A terminal job is <see cref="ControlAction.Rejected"/>.
    /// The transition is audited (job.reprioritized); <paramref name="reasonMessage"/> is the audit event's message.
    /// </summary>
    Task<ReprioritizeJobResponse> ReprioritizeAsync(
        JobLookup job,
        JobPriority priority,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Update the stored input of the job, in any status except <c>Executing</c>, where
    /// a handler may already have read it, compare-and-set on <paramref name="expectedVersion"/> when given; the outcomes
    /// are on <see cref="UpdateJobInputResponse.Action"/>. Completed steps keep what they computed from the old input, so a
    /// restart replays them, and a recompute is a new job. The event (<c>job.input-updated</c>) carries the previous
    /// payload's format and byte count, never the payload, beside <paramref name="reasonMessage"/>. A job keeps having an
    /// input: <see cref="JobPayload.None"/> throws <see cref="ArgumentException"/>.
    /// </summary>
    Task<UpdateJobInputResponse> UpdateInputAsync(
        JobLookup job,
        JobPayload input,
        string? reasonMessage = null,
        long? expectedVersion = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Typed-payload variant of
    /// <see cref="RaiseSignalAsync(JobLookup, string, JobPayload, CancellationToken)"/>. <paramref name="value"/> is
    /// JSON-serialized and stored on the signal; a handler reads it via
    /// <c>ctx.WaitSignalAsync&lt;T&gt;(name)</c>.
    /// </summary>
    Task<RaiseJobSignalResponse> RaiseSignalAsync<T>(JobLookup job, string name, T value, CancellationToken ct = default);

    /// <summary>
    /// Raises the signal with a pre-formed payload: stores
    /// <paramref name="value"/> on the signal verbatim under its <c>Format</c>, read by
    /// <c>ctx.WaitSignalAsync&lt;T&gt;(name)</c>; <see cref="JobPayload.None"/> raises a presence-only signal. A raise that
    /// comes before the handler reaches its wait is stored, and the wait takes it when it comes. The HTTP
    /// signal endpoint uses it to pass a request body through as JSON without binding the handler's type.
    /// </summary>
    Task<RaiseJobSignalResponse> RaiseSignalAsync(JobLookup job, string name, JobPayload value, CancellationToken ct = default);

    /// <summary>
    /// Raises the signal with no value, for a wait that only needs to hear that something happened: the short form of
    /// <see cref="RaiseSignalAsync(JobLookup, string, JobPayload, CancellationToken)"/> with
    /// <see cref="JobPayload.None"/>.
    /// </summary>
    Task<RaiseJobSignalResponse> RaiseSignalAsync(JobLookup job, string name, CancellationToken ct = default) =>
        RaiseSignalAsync(job, name, JobPayload.None, ct);

    /// <summary>
    /// Clears the signal <paramref name="name"/> from a finished job, or from a permanent job between firings, so its
    /// next wait for the signal waits again. To give a finished job's signal a new value, clear it, restart the job, then
    /// raise it. A system job keeps its signals: the clear answers Rejected with reason <c>system-job</c>.
    /// </summary>
    Task<ClearJobSignalResponse> ClearSignalAsync(JobLookup job, string name, CancellationToken ct = default);

    /// <summary>Schedules domain (get/list/pause/resume/trigger/preview). See <see cref="ISchedules"/>.</summary>
    ISchedules Schedules { get; }

    /// <summary>Calendar catalog domain (list/get/save draft/archive). See <see cref="ICalendars"/>.</summary>
    ICalendars Calendars { get; }

    /// <summary>Job definitions domain (overrides/detail/list). See <see cref="IDefinitions"/>.</summary>
    IDefinitions Definitions { get; }

    /// <summary>Workers domain (list). See <see cref="IWorkers"/>.</summary>
    IWorkers Workers { get; }

    /// <summary>Alerts domain (list). See <see cref="IAlerts"/>.</summary>
    IAlerts Alerts { get; }

    /// <summary>Tenants domain (register/list). See <see cref="ITenants"/>.</summary>
    ITenants Tenants { get; }

    /// <summary>Namespaces domain (get/list/suspend/resume/update). See <see cref="INamespaces"/>.</summary>
    INamespaces Namespaces { get; }

    /// <summary>Exact searchable metadata attachments. See <see cref="ITags"/>.</summary>
    ITags Tags { get; }

    /// <summary>
    /// Named counters for numbers an application gives out, such as an invoice's. See <see cref="ISequences"/>. A class of the
    /// application's own that implements this interface and does not forward the property throws
    /// <see cref="NotSupportedException"/> here.
    /// </summary>
    ISequences Sequences =>
        throw new NotSupportedException(
            $"{GetType().Name} does not implement IJobs.Sequences: return the Sequences of the IJobs it wraps, or an ISequences of its own."
        );

    /// <summary>External-outbox domain (sources/quarantine/requeue/discard). See <see cref="IOutbox"/>.</summary>
    IOutbox Outbox { get; }

    /// <summary>Cross-resource ledger reads (audit trail, overview, which ledger). See <see cref="ILedger"/>.</summary>
    ILedger Ledger { get; }

    /// <summary>
    /// The durable provider backing this runtime (surfaced by the capabilities read). Null on a hub, a host that selects
    /// no provider and reaches other ledgers by their API: every call there that reads or writes the host's own ledger
    /// throws <see cref="LedgerRequiredException"/>.
    /// </summary>
    DbProvider? Provider { get; }
}
