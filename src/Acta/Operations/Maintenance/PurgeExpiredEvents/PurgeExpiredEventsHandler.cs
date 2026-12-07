namespace Acta;

/// <summary><see cref="MaintenanceOperations.PurgeExpiredEventsAsync"/>: one batch, one round trip.</summary>
internal sealed class PurgeExpiredEventsHandler(IDbSession session)
{
    public async Task<PurgeExpiredEventsResponse> HandleAsync(PurgeExpiredEventsCommand command, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(command.BatchSize);
        var rows = await session.ExecuteAsync(
            new StoreCommand("PurgeExpiredEvents"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Event.NamespaceId, command.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeCutoffUtc, command.CutoffUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeBatchSize, command.BatchSize);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeAfterCreatedUtc, command.AfterCreatedUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeAfterEventId, command.AfterEventId);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeProtectedJobIds, command.ProtectedJobIdsJson);
            },
            static reader => new PurgeExpiredEventsResponse(
                reader.GetInt32(0),
                DbCellCoercion.ToUtc(reader.GetValue(1)),
                reader.GetInt64(2)
            ),
            ct
        );

        return rows.Single();
    }
}
