namespace Acta;

/// <summary><see cref="MaintenanceOperations.PurgeUnusedLanesAsync"/>: one batch, one round trip.</summary>
internal sealed class PurgeUnusedLanesHandler(IDbSession session)
{
    public async Task<PurgeUnusedLanesResponse> HandleAsync(PurgeUnusedLanesCommand command, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(command.BatchSize);
        var rows = await session.ExecuteAsync(
            new StoreCommand("PurgeUnusedLanes"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Lane.NamespaceId, command.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeBatchSize, command.BatchSize);
            },
            static reader => new PurgeUnusedLanesResponse(reader.GetInt32(0)),
            ct
        );

        return rows.Single();
    }
}
