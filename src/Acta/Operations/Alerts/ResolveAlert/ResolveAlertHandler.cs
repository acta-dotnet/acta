namespace Acta;

/// <summary>
/// <see cref="IAlerts.ResolveAsync"/>: after the ref's ledger check, one routine call answering the action and the alert's
/// timestamps. It settles delivery as <see cref="AlertsOperations.ResolveAlertsAsync"/> does.
/// </summary>
internal sealed class ResolveAlertHandler(GetLedgerHandler getLedger, IDbSession session)
{
    public async Task<ResolveAlertResponse> HandleAsync(ResolveAlertCommand command, CancellationToken ct)
    {
        await getLedger.CheckAsync(command.AlertRef, ct);
        var row = await session.ExecuteOneAsync(
            new StoreCommand("ResolveAlert"),
            cmd => AlertControl.Bind(cmd, session.Dialect, command.AlertRef, command.ReasonMessage, command.Actor),
            DbProjectionResolver.Resolve<ResolveAlertRow>(),
            ct
        );
        return new(new AlertRef(command.AlertRef.Value, session.LedgerName), row.Action, row.AcknowledgedAtUtc, row.ResolvedAtUtc);
    }
}

/// <summary>
/// The row a resolve answers: the action plus the alert's <c>acknowledged_at_utc</c> / <c>resolved_at_utc</c>
/// after the attempt.
/// </summary>
[DbProjection]
internal sealed record ResolveAlertRow(ControlAction Action, DateTime? AcknowledgedAtUtc, DateTime? ResolvedAtUtc);
