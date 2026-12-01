namespace Acta;

/// <summary><see cref="WorkersOperations.ReleaseGoneWorkersAsync"/>: one round trip.</summary>
internal sealed class ReleaseGoneWorkersHandler(IDbSession session)
{
    public Task HandleAsync(ReleaseGoneWorkersCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("ReleaseGoneWorkers"),
            cmd => cmd.Add(session.Dialect, ActaSchema.Sql.WorkerIdsJson, DbParams.JsonIdArray(command.WorkerIds)),
            ct
        );
}
