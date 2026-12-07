namespace Acta;

/// <summary>
/// Locks the namespace's schedule lock exclusive (after <c>sys</c> shared) when executing inside a caller transaction,
/// and reads the definition, existing schedule, and optional tenant state that <see cref="UpsertScheduleHandler"/> validates.
/// </summary>
internal sealed class GetScheduleUpsertTargetHandler(IDbSession session)
{
    public async Task<GetScheduleUpsertTargetResponse?> HandleAsync(GetScheduleUpsertTargetQuery query, CancellationToken ct)
    {
        if (query.Transaction is { } tx)
        {
            var rows = await session.ExecuteInTransactionAsync(
                tx,
                new StoreCommand("GetScheduleUpsertTarget"),
                cmd => Bind(cmd, query),
                DbProjectionResolver.Resolve<GetScheduleUpsertTargetResponse>(),
                ct
            );
            return rows.Count > 0 ? rows[0] : null;
        }

        return await session.RunInTransactionAsync(
            async (tx2, token) =>
            {
                var rows = await session.ExecuteInTransactionAsync(
                    tx2,
                    new StoreCommand("GetScheduleUpsertTarget"),
                    cmd => Bind(cmd, query),
                    DbProjectionResolver.Resolve<GetScheduleUpsertTargetResponse>(),
                    token
                );
                return rows.Count > 0 ? rows[0] : null;
            },
            commit: static _ => false,
            ct
        );
    }

    private void Bind(System.Data.Common.DbCommand cmd, GetScheduleUpsertTargetQuery query)
    {
        cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, query.JobNamespace);
        cmd.Add(session.Dialect, ActaSchema.Sql.JobNameFilter, query.JobName);
        cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleName, query.ScheduleName);
        cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, query.TenantName);
    }
}
