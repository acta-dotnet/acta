namespace Acta;

/// <summary><see cref="WorkersOperations.StopWorkerAsync"/>: one round trip, no result.</summary>
internal sealed class StopWorkerHandler(IDbSession session)
{
    public Task HandleAsync(StopWorkerCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("StopWorker"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.NamespaceId, command.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.WorkerId, command.WorkerId));
            },
            ct
        );
}
