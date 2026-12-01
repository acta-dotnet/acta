namespace Acta;

/// <summary><see cref="OutboxOperations.Source.ListQuarantinedRowsAsync"/>: one keyset read of the source's Quarantined rows.</summary>
internal sealed class ListQuarantinedOutboxRowsHandler(IDbSession session)
{
    public async Task<ListQuarantinedOutboxRowsResponse> HandleAsync(ListQuarantinedOutboxRowsQuery query, CancellationToken ct) =>
        new(
            await session.QueryListAsync(
                "ListQuarantinedOutboxRows",
                cmd =>
                {
                    cmd.Add(session.Dialect, OutboxSchema.Sql.PageSize, query.PageSize);
                    cmd.Add(session.Dialect, OutboxSchema.Sql.AfterJobRef, query.AfterJobRef);
                },
                DbProjectionResolver.Resolve<ListQuarantinedOutboxItem>(),
                ct
            )
        );
}
