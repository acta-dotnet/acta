namespace Acta;

/// <summary><see cref="MaintenanceOperations.PurgeExpiredJobsAsync"/>: one batch, one round trip.</summary>
internal sealed class PurgeExpiredJobsHandler(IDbSession session)
{
    public async Task<PurgeExpiredJobsResponse> HandleAsync(PurgeExpiredJobsCommand command, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(command.BatchSize);
        var rows = await session.ExecuteAsync(
            new StoreCommand("PurgeExpiredJobs"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.NamespaceId, command.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeCutoffUtc, command.CutoffUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeBatchSize, command.BatchSize);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeAfterRetentionUtc, command.After?.RetentionUntilUtc ?? DateTime.MinValue);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeAfterJobId, command.After?.JobId ?? 0);
                cmd.Add(session.Dialect, ActaSchema.Sql.PurgeProtectedJobIds, command.ProtectedJobIdsJson);
            },
            static reader => new PurgeExpiredJobsResponse(
                reader.GetInt32(0),
                reader.IsDBNull(1) ? null : new RetentionCursor(DbCellCoercion.ToUtc(reader.GetValue(1)), reader.GetInt64(2))
            ),
            ct
        );

        return rows.Single();
    }
}
