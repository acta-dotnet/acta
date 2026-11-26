namespace Acta;

/// <summary><see cref="IJobs.GetResultAsync(JobLookup, CancellationToken)"/>: resolves the lookup, then reads the stored result.</summary>
internal sealed class GetJobResultHandler(GetJobIdHandler getJobId, IDbSession session, ISqlDialect dialect)
{
    public async Task<GetJobResultResponse?> HandleAsync(GetJobResultQuery query, CancellationToken ct) =>
        await ReadAsync(query.Job, executionNumber: null, ct) is { } row ? new GetJobResultResponse(row.Payload) : null;

    /// <summary><see cref="ReadAsync(long, long?, CancellationToken)"/> for the job the lookup names; null when no job matches.</summary>
    internal async ValueTask<GetJobResultRow?> ReadAsync(JobLookup job, long? executionNumber, CancellationToken ct) =>
        await getJobId.HandleAsync(new GetJobIdQuery(job), ct) is { JobId: var jobId } ? await ReadAsync(jobId, executionNumber, ct) : null;

    /// <summary>
    /// The job's stored result, or null when there is none or <paramref name="executionNumber"/> did not store it. Every
    /// claim and restart clears the result, so a stored one belongs to the runtime's current execution number.
    /// </summary>
    internal Task<GetJobResultRow?> ReadAsync(long jobId, long? executionNumber, CancellationToken ct) =>
        session.QueryPayloadAsync(
            dialect,
            "GetJobResult",
            cmd =>
            {
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.JobState.JobId, jobId));
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.JobState.ExecutionNumber, executionNumber));
            },
            DbProjectionResolver.Resolve<GetJobResultRow>(),
            ct
        );
}
