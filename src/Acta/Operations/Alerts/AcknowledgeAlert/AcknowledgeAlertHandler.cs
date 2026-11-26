namespace Acta;

/// <summary>
/// <see cref="IAlerts.AcknowledgeAsync"/>: after the ref's ledger check, one routine call answering the action and the
/// alert's timestamps.
/// </summary>
internal sealed class AcknowledgeAlertHandler(GetLedgerHandler getLedger, IDbSession session, ISqlDialect dialect)
{
    public async Task<AcknowledgeAlertResponse> HandleAsync(AcknowledgeAlertCommand command, CancellationToken ct)
    {
        await getLedger.CheckAsync(command.AlertRef, ct);
        var row = await session.ExecuteOneAsync(
            new StoreCommand("AcknowledgeAlert"),
            cmd => AlertControl.Bind(cmd, dialect, command.AlertRef, command.ReasonMessage, command.Actor),
            DbProjectionResolver.Resolve<AcknowledgeAlertRow>(),
            ct
        );
        return new(new AlertRef(command.AlertRef.Value, session.LedgerName), row.Action, row.AcknowledgedAtUtc, row.ResolvedAtUtc);
    }
}
