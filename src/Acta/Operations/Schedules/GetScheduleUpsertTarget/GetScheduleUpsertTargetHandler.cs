namespace Acta;

/// <summary>
/// Locks the namespace's schedule lock exclusive (after <c>sys</c> shared) inside the caller's transaction,
/// and reads the definition, existing schedule, and optional tenant state that <see cref="UpsertScheduleHandler"/> validates.
/// </summary>
internal sealed class GetScheduleUpsertTargetHandler(IDbSession session)
{
    public async Task<GetScheduleUpsertTargetResponse?> HandleAsync(GetScheduleUpsertTargetQuery query, CancellationToken ct)
    {
        var rows = await session.ExecuteInTransactionAsync(
            query.Transaction,
            new StoreCommand("GetScheduleUpsertTarget"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, query.JobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Sql.JobNameFilter, query.JobName);
                cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleName, query.ScheduleName);
                cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, query.TenantName);
            },
            DbProjectionResolver.Resolve<GetScheduleUpsertTargetResponse>(),
            ct
        );
        return rows.Count > 0 ? rows[0] : null;
    }
}
