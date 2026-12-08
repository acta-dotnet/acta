namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.GetScheduleFiringAsync"/>: the envelope of the firing an attempt holds, read under the
/// execution fence (<c>docs/sql-internals.md</c>, "Execution fence") so an attempt that lost its job never sees the
/// envelope of the firing that replaced its own. Null when the attempt no longer holds the job or the job has no
/// envelope, which is an ordinary job.
/// </summary>
internal sealed class GetScheduleFiringHandler(IDbSession session)
{
    public async Task<GetScheduleFiringResponse?> HandleAsync(GetScheduleFiringQuery query, CancellationToken ct)
    {
        var fence = query.Fence;
        var row = await session.QuerySingleAsync(
            "GetScheduleFiring",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, fence.JobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, fence.ExecutionNumber);
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, fence.WorkerId);
            },
            DbProjectionResolver.Resolve<GetScheduleFiringRow>(),
            ct
        );
        return row?.Value is { } value && FiringEnvelope.FromJson(value) is { } firing ? new(firing, row.FirstAttempt) : null;
    }
}

[DbProjection(ByName = true)]
internal sealed class GetScheduleFiringRow
{
    public readonly byte[]? Value;
    public readonly bool FirstAttempt;

    public GetScheduleFiringRow(byte[]? Value, bool FirstAttempt)
    {
        this.Value = Value;
        this.FirstAttempt = FirstAttempt;
    }
}
