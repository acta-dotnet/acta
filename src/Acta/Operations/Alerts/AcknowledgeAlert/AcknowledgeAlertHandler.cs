namespace Acta;

/// <summary>
/// <see cref="IAlerts.AcknowledgeAsync"/>: after the ref's ledger check, one routine call answering the action and the
/// alert's timestamps.
/// </summary>
internal sealed class AcknowledgeAlertHandler(GetLedgerHandler getLedger, IDbSession session)
{
    public async Task<AcknowledgeAlertResponse> HandleAsync(AcknowledgeAlertCommand command, CancellationToken ct)
    {
        await getLedger.CheckAsync(command.AlertRef, ct);
        var row = await session.ExecuteOneAsync(
            new StoreCommand("AcknowledgeAlert"),
            cmd => AlertControl.Bind(cmd, session.Dialect, command.AlertRef, command.ReasonMessage, command.Actor),
            DbProjectionResolver.Resolve<AcknowledgeAlertRow>(),
            ct
        );
        return new(new AlertRef(command.AlertRef.Value, session.LedgerName), row.Action, row.AcknowledgedAtUtc, row.ResolvedAtUtc);
    }
}

/// <summary>
/// The row an acknowledge answers: the action plus the alert's <c>acknowledged_at_utc</c> / <c>resolved_at_utc</c>
/// after the attempt.
/// </summary>
[DbProjection]
internal sealed class AcknowledgeAlertRow
{
    public readonly ControlAction Action;
    public readonly DateTime? AcknowledgedAtUtc;
    public readonly DateTime? ResolvedAtUtc;

    public AcknowledgeAlertRow(ControlAction Action, DateTime? AcknowledgedAtUtc, DateTime? ResolvedAtUtc)
    {
        this.Action = Action;
        this.AcknowledgedAtUtc = AcknowledgedAtUtc;
        this.ResolvedAtUtc = ResolvedAtUtc;
    }
}
