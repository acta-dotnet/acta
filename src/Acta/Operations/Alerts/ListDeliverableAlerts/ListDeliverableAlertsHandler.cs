namespace Acta;

/// <summary><see cref="AlertsOperations.ListDeliverableAlertsAsync"/>: one read of the alerts due for delivery.</summary>
internal sealed class ListDeliverableAlertsHandler(IDbSession session)
{
    public async Task<ListDeliverableAlertsResponse> HandleAsync(ListDeliverableAlertsQuery query, CancellationToken ct) =>
        new(
            await session.QueryListAsync(
                "ListDeliverableAlerts",
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Alert.NamespaceId, query.NamespaceId);
                    cmd.Add(session.Dialect, ActaSchema.Sql.AlertBatchSize, query.BatchSize);
                    cmd.Add(session.Dialect, ActaSchema.Sql.AlertCursorUtc, query.Cursor.CreatedAtUtc);
                    cmd.Add(session.Dialect, ActaSchema.Sql.CursorExecutionNumber, query.Cursor.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.Sql.CursorEventId, query.Cursor.EventId);
                    cmd.Add(session.Dialect, ActaSchema.Sql.AlertAfterCreatedAtUtc, query.After?.CreatedAtUtc ?? DateTime.UnixEpoch);
                    cmd.Add(session.Dialect, ActaSchema.Sql.AlertAfterId, query.After?.AlertId ?? 0);
                },
                DbProjectionResolver.Resolve<DeliverableAlert>(session.LedgerName),
                ct
            )
        );
}
