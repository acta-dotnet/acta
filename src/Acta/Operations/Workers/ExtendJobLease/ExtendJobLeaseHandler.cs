namespace Acta;

/// <summary><see cref="WorkersOperations.ExtendJobLeaseAsync"/>: one round trip.</summary>
internal sealed class ExtendJobLeaseHandler(IDbSession session)
{
    public async Task<ExtendJobLeaseResponse> HandleAsync(ExtendJobLeaseCommand command, CancellationToken ct)
    {
        var rows = await session.ExecuteAsync(
            new StoreCommand("ExtendJobLease"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.WorkerId);
                cmd.Add(session.Dialect, ActaSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds);
                cmd.Add(session.Dialect, ActaSchema.JobState.JobId, command.JobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.ExecutionNumber);
            },
            static reader => reader.GetInt64(0),
            ct
        );
        return new ExtendJobLeaseResponse(rows.Count > 0);
    }
}
