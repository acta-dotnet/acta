namespace Acta;

/// <summary>
/// What one enqueue outside a transaction answers: the <see cref="EnqueueJobResponse"/> plus the reads and verbs that follow the job,
/// each forwarded to <see cref="IJobs"/> by its committed id, so none pays an extra lookup. Being the response, it
/// passes wherever one is taken. <see cref="IJobs.GetHandleAsync(JobRef, CancellationToken)"/> rebuilds one from a ref in another process.
/// </summary>
public record JobHandle : EnqueueJobResponse
{
    private readonly IJobs _jobs;

    /// <summary>A handle on a committed job; a test double of <see cref="IJobs"/> builds one directly.</summary>
    public JobHandle(IJobs jobs, long jobId, JobRef jobRef, EnqueueJobAction action)
        : base(jobId, jobRef, action)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        _jobs = jobs;
    }

    /// <inheritdoc cref="IJobs.GetStatusAsync"/>
    public Task<GetJobStatusResponse?> GetStatusAsync(CancellationToken ct = default) => _jobs.GetStatusAsync(this, ct);

    /// <inheritdoc cref="IJobs.WaitAsync"/>
    public Task<JobOutcome> WaitAsync(TimeSpan? timeout = null, CancellationToken ct = default) => _jobs.WaitAsync(this, timeout, ct);

    /// <inheritdoc cref="IJobs.WaitAsync{TResult}"/>
    public Task<JobOutcome<TResult>> WaitAsync<TResult>(TimeSpan? timeout = null, CancellationToken ct = default)
        where TResult : notnull => _jobs.WaitAsync<TResult>(this, timeout, ct);

    /// <inheritdoc cref="IJobs.GetResultAsync{TResult}"/>
    public Task<TResult> GetResultAsync<TResult>(CancellationToken ct = default)
        where TResult : notnull => _jobs.GetResultAsync<TResult>(this, ct);

    /// <inheritdoc cref="IJobs.TryGetResultAsync{TResult}"/>
    public Task<(bool Found, TResult? Value)> TryGetResultAsync<TResult>(CancellationToken ct = default) =>
        _jobs.TryGetResultAsync<TResult>(this, ct);

    /// <inheritdoc cref="IJobs.CancelAsync"/>
    public Task<CancelJobResponse> CancelAsync(string? reasonMessage = null, CancellationToken ct = default) =>
        _jobs.CancelAsync(this, reasonMessage, ct: ct);

    /// <inheritdoc cref="IJobs.ExplainAsync"/>
    public Task<ExplainJobResponse?> ExplainAsync(CancellationToken ct = default) => _jobs.ExplainAsync(this, ct);

    /// <summary>
    /// Two handles of one type are equal when they name one job, whichever call answered them, whoever its operator
    /// is and whether or not its ref carries the ledger's address, so a handle keys a dictionary.
    /// </summary>
    public virtual bool Equals(JobHandle? other) =>
        other is not null && EqualityContract == other.EqualityContract && JobRef.Value == other.JobRef.Value;

    /// <inheritdoc/>
    public override int GetHashCode() => JobRef.Value.GetHashCode();
}

/// <summary>
/// A <see cref="JobHandle"/> from a result-bearing contract: <see cref="WaitAsync"/>, <see cref="GetResultAsync"/> and
/// <see cref="TryGetResultAsync"/> answer the job's <typeparamref name="TResult"/> without naming it again.
/// </summary>
public sealed record JobHandle<TResult> : JobHandle
    where TResult : notnull
{
    /// <inheritdoc cref="JobHandle(IJobs, long, JobRef, EnqueueJobAction)"/>
    public JobHandle(IJobs jobs, long jobId, JobRef jobRef, EnqueueJobAction action)
        : base(jobs, jobId, jobRef, action) { }

    /// <inheritdoc cref="IJobs.WaitAsync{TResult}"/>
    public new Task<JobOutcome<TResult>> WaitAsync(TimeSpan? timeout = null, CancellationToken ct = default) =>
        WaitAsync<TResult>(timeout, ct);

    /// <inheritdoc cref="IJobs.GetResultAsync{TResult}"/>
    public Task<TResult> GetResultAsync(CancellationToken ct = default) => GetResultAsync<TResult>(ct);

    /// <inheritdoc cref="IJobs.TryGetResultAsync{TResult}"/>
    public Task<(bool Found, TResult? Value)> TryGetResultAsync(CancellationToken ct = default) => TryGetResultAsync<TResult>(ct);
}
