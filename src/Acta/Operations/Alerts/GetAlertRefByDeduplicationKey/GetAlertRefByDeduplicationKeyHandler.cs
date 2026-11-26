namespace Acta;

/// <summary>The open alert holding a deduplication key within a namespace, the incident a handler resolves by key.</summary>
internal sealed class GetAlertRefByDeduplicationKeyHandler(IDbSession session, ISqlDialect dialect)
{
    public async ValueTask<GetAlertRefByDeduplicationKeyResponse?> HandleAsync(
        GetAlertRefByDeduplicationKeyQuery query,
        CancellationToken ct
    ) =>
        await session.QuerySingleAsync(
            "GetAlertRefByDeduplicationKey",
            cmd =>
            {
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Alert.NamespaceId, query.NamespaceId));
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Alert.DeduplicationKey, query.DeduplicationKey));
            },
            reader => new GetAlertRefByDeduplicationKeyResponse(new AlertRef(reader.GetGuid(0), session.LedgerName)),
            ct
        );
}
