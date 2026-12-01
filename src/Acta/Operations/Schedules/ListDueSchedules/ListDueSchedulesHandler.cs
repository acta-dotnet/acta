namespace Acta;

/// <summary><see cref="SchedulesOperations.ListDueSchedulesAsync"/>: the one read an admission pass makes before it plans.</summary>
internal sealed class ListDueSchedulesHandler(IDbSession session)
{
    public async Task<ListDueSchedulesResponse> HandleAsync(ListDueSchedulesQuery query, CancellationToken ct) =>
        new(
            await session.QueryListAsync(
                "ListDueSchedules",
                cmd =>
                {
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Namespace.NamespaceId, query.NamespaceId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.NowUtc, query.NowUtc));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.PageTake, query.Take));
                },
                DbProjectionResolver.Resolve<DueSchedule>(),
                ct
            )
        );
}
