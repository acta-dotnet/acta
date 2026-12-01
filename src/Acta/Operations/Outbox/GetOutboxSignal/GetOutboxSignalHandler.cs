namespace Acta;

/// <summary><see cref="OutboxOperations.GetOutboxSignalAsync"/>: one read.</summary>
internal sealed class GetOutboxSignalHandler(IDbSession session)
{
    public async Task<GetOutboxSignalResponse?> HandleAsync(GetOutboxSignalQuery query, CancellationToken ct) =>
        await session.QuerySingleAsync(
            "GetOutboxSignal",
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.JobId, query.JobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.CheckpointName, query.Name));
            },
            DbProjectionResolver.Resolve<CheckpointValue>(),
            ct
        )
            is { } signal
            ? new GetOutboxSignalResponse(signal)
            : null;
}
