namespace Acta;

/// <summary><see cref="AlertsOperations.ResolveAlertsAsync"/>: one batch.</summary>
internal sealed class ResolveAlertsHandler(IDbSession session)
{
    public Task HandleAsync(ResolveAlertsCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("ResolveAlerts"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Alert.NamespaceId, command.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.Alert.JobId, command.JobId);
                cmd.Add(session.Dialect, ActaSchema.Sql.SourceExecutionNumber, command.SourceExecutionNumber);
            },
            ct
        );
}
