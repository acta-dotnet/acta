using System.Globalization;

namespace Acta;

/// <summary><see cref="ITenants.ListAsync"/>: tenants by name ascending, one keyset page at a time.</summary>
internal sealed class ListTenantsHandler(IDbSession session)
{
    public async Task<ListTenantsResponse> HandleAsync(ListTenantsQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        // The SQL matches the lower-cased term as a literal substring of the lower-cased columns.
        var search = string.IsNullOrWhiteSpace(query.NameContains) ? null : query.NameContains.Trim().ToLowerInvariant();
        var tags = TagFilterJson.Normalize(query.Tags, nameof(ListTenantsQuery));
        var paging = Paging.Start(
            "ListTenants",
            "tenant_name asc",
            [CursorKeyKind.Text],
            query.Cursor,
            query.PageSize,
            [("search", search), ("status", ((byte?)query.Status)?.ToString(CultureInfo.InvariantCulture)), ("tags", tags)]
        );

        var (rows, total) = await session.QueryPageAsync(
            "ListTenants",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Sql.TenantSearch, search);
                cmd.Add(session.Dialect, ActaSchema.Tenant.TenantStatusCode, query.Status);
                cmd.Add(session.Dialect, ActaSchema.Sql.TagFiltersJson, tags);
                cmd.Add(session.Dialect, ActaSchema.Sql.CursorTenantName, (string?)paging.After?[0]);
                cmd.Add(session.Dialect, ActaSchema.Sql.PageTake, paging.Fetch);
                cmd.Add(session.Dialect, ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null);
            },
            DbProjectionResolver.Resolve<ListTenantsItem>(),
            ct
        );
        var (items, nextCursor, hasMore, pageSize, totalCount) = paging.Page(rows, total, static item => [item.TenantName]);
        return new ListTenantsResponse(items, nextCursor, hasMore, pageSize, totalCount);
    }
}
