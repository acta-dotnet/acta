namespace Acta;

/// <summary><see cref="ICalendars.ListVersionsAsync"/>: one keyset page of the family's versions, newest first.</summary>
internal sealed class ListCalendarVersionsHandler(IDbSession session)
{
    public async Task<ListCalendarVersionsResponse> HandleAsync(ListCalendarVersionsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (jobNamespace, calendarName) = CalendarControl.Names(query.Calendar);
        var paging = Paging.Start(
            "ListCalendarVersions",
            "version desc",
            [CursorKeyKind.Int],
            query.Cursor,
            query.PageSize,
            [("namespace", jobNamespace), ("calendar", calendarName)]
        );
        var (rows, total) = await session.QueryPageAsync(
            "ListCalendarVersions",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, jobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Calendar.CalendarName, calendarName);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorVersion, (int?)paging.After?[0]);
                cmd.Add(session.Dialect, ActaSchema.Sql.PageTake, paging.Fetch);
                cmd.Add(session.Dialect, ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null);
            },
            DbProjectionResolver.Resolve<ListCalendarVersionsItem>(),
            ct
        );
        var (items, nextCursor, hasMore, pageSize, totalCount) = paging.Page(rows, total, static item => [item.Version]);
        return new ListCalendarVersionsResponse(items, nextCursor, hasMore, pageSize, totalCount);
    }
}
