namespace Acta;

/// <summary><see cref="WorkersOperations.StopWorkerAsync"/>: one round trip, no result.</summary>
internal sealed class StopWorkerHandler(IDbSession session)
{
    public Task HandleAsync(StopWorkerCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("StopWorker"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.NamespaceId, command.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.Worker.WorkerId, command.WorkerId);
            },
            ct
        );
}
