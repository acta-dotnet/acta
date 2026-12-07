namespace Acta;

/// <summary>
/// <see cref="ISchedules.ListAsync"/>: the live list pages by next occurrence; the full list, which includes schedules
/// with no next occurrence, pages by schedule id.
/// </summary>
internal sealed class ListSchedulesHandler(IDbSession session)
{
    public async Task<ListSchedulesResponse> HandleAsync(ListSchedulesQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var jobNamespace = QueryValidation.ValidateNamespace(query.JobNamespace, nameof(query.JobNamespace));
        var jobName = QueryValidation.ValidateJobName(query.JobName, jobNamespace, nameof(query.JobName));
        QueryValidation.ValidateEnum(query.Origin, nameof(query.Origin));
        if (query.Origin == ScheduleOriginCode.Unspecified)
        {
            throw new InvalidQueryException($"{nameof(query.Origin)} must be declared or dynamic.");
        }
        var tenantName = QueryValidation.ValidateExtendedName(query.TenantName, nameof(query.TenantName));

        var liveOnly = query.LiveOnly is null or true ? true : (bool?)null;
        ReadOnlySpan<(string, string?)> filters =
        [
            ("ns", jobNamespace),
            ("name", jobName),
            ("live", liveOnly?.ToString()),
            ("origin", query.Origin?.Code),
            ("tenant", tenantName),
        ];
        var paging = liveOnly is true
            ? Paging.Start(
                "ListSchedules",
                "next_occurrence_at_utc asc, schedule_id asc",
                [CursorKeyKind.Utc, CursorKeyKind.Long],
                query.Cursor,
                query.PageSize,
                filters
            )
            : Paging.Start("ListSchedules", "schedule_id asc", [CursorKeyKind.Long], query.Cursor, query.PageSize, filters);
        var after = paging.After;
        var keyOffset = liveOnly is true ? 1 : 0;

        var (rows, total) = await session.QueryPageAsync(
            "ListSchedules",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, jobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Sql.JobNameFilter, jobName);
                cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleOriginCode, query.Origin);
                cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, tenantName);
                cmd.Add(session.Dialect, ActaSchema.Sql.LiveOnlyFlag, liveOnly);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorNextOccurrenceAtUtc, liveOnly is true ? (DateTime?)after?[0] : null);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorId, (long?)after?[keyOffset]);
                cmd.Add(session.Dialect, ActaSchema.Sql.PageTake, paging.Fetch);
                cmd.Add(session.Dialect, ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null);
            },
            DbProjectionResolver.Resolve<ListSchedulesItem>(session.LedgerName),
            ct
        );

        // The live list holds only rows with a next occurrence, so its first cursor key is always present.
        var (items, nextCursor, hasMore, pageSize, totalCount) = liveOnly is true
            ? paging.Page(rows, total, static item => [item.NextOccurrenceAtUtc!.Value, (long)item.ScheduleId])
            : paging.Page(rows, total, static item => [(long)item.ScheduleId]);
        return new ListSchedulesResponse(items, nextCursor, hasMore, pageSize, totalCount);
    }
}
