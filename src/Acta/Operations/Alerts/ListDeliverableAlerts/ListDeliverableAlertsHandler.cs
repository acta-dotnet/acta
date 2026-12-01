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
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.NamespaceId, query.NamespaceId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.AlertBatchSize, query.BatchSize));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.AlertCursorUtc, query.Cursor.Utc));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CursorExecutionNumber, query.Cursor.ExecutionNumber));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CursorEventId, query.Cursor.EventId));
                },
                DbProjectionResolver.Resolve<DeliverableAlert>(session.LedgerName),
                ct
            )
        );
}
