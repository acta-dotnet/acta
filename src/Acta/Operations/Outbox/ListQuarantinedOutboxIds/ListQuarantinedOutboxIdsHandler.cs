namespace Acta;

/// <summary><see cref="OutboxOperations.Source.ListQuarantinedIdsAsync"/>: one read of the Quarantined rows a command targets.</summary>
internal sealed class ListQuarantinedOutboxIdsHandler(IDbSession session)
{
    public async Task<ListQuarantinedOutboxIdsResponse> HandleAsync(ListQuarantinedOutboxIdsQuery query, CancellationToken ct)
    {
        var rows = await session.QueryListAsync(
            "ListQuarantinedOutboxIds",
            cmd => cmd.Add(session.Dialect, OutboxSchema.Sql.JobRefsOptional, OutboxJson.OptionalIdArray(query.JobRefs)),
            DbProjectionResolver.Resolve<ListQuarantinedOutboxIdsRow>(),
            ct
        );
        return new ListQuarantinedOutboxIdsResponse([.. rows.Select(static row => row.JobRef)]);
    }
}

/// <summary>The id of one Quarantined row the command targets.</summary>
[DbProjection]
internal sealed class ListQuarantinedOutboxIdsRow
{
    public readonly Guid JobRef;

    public ListQuarantinedOutboxIdsRow(Guid JobRef)
    {
        this.JobRef = JobRef;
    }
}
