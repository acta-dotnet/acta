namespace Acta;

/// <summary><see cref="AlertsOperations.ResolveAlertsAsync"/>: one batch.</summary>
internal sealed class ResolveAlertsHandler(IDbSession session)
{
    public Task HandleAsync(ResolveAlertsCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("ResolveAlerts"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.NamespaceId, command.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Alert.JobId, command.JobId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.SourceExecutionNumber, command.SourceExecutionNumber));
            },
            ct
        );
}
