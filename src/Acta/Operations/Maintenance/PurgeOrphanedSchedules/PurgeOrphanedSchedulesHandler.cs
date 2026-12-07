namespace Acta;

/// <summary><see cref="MaintenanceOperations.PurgeOrphanedSchedulesAsync"/>: one batch, one round trip.</summary>
internal sealed class PurgeOrphanedSchedulesHandler(IDbSession session)
{
    public async Task<PurgeOrphanedSchedulesResponse> HandleAsync(PurgeOrphanedSchedulesCommand command, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(command.BatchSize);
        var rows = await session.ExecuteAsync(
            new StoreCommand("PurgeOrphanedSchedules"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Schedule.NamespaceId, command.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeCutoffUtc, command.CutoffUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeBatchSize, command.BatchSize);
            },
            static reader => new PurgeOrphanedSchedulesResponse(reader.GetInt32(0)),
            ct
        );

        return rows.Single();
    }
}
