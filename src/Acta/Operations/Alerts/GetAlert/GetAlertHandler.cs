namespace Acta;

/// <summary><see cref="IAlerts.GetAsync"/>: one point read by ref, after the ref's ledger check.</summary>
internal sealed class GetAlertHandler(GetLedgerHandler getLedger, IDbSession session, ISqlDialect dialect)
{
    public async Task<GetAlertResponse?> HandleAsync(GetAlertQuery query, CancellationToken ct)
    {
        await getLedger.CheckAsync(query.AlertRef, ct);
        return await session.QuerySingleAsync(
            "GetAlert",
            cmd => cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Alert.AlertRef, query.AlertRef.Value)),
            DbProjectionResolver.Resolve<GetAlertResponse>(session.LedgerName),
            ct
        );
    }
}
