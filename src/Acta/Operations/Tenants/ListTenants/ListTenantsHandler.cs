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
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.TenantSearch, search));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Tenant.TenantStatusCode, query.Status));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.TagFiltersJson, tags));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CursorTenantName, (string?)paging.After?[0]));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.PageTake, paging.Fetch));
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(ActaSchema.Sql.IncludeTotalFlag, query.IncludeTotal ? true : (bool?)null)
                );
            },
            DbProjectionResolver.Resolve<ListTenantsItem>(),
            ct
        );
        var (items, nextCursor, hasMore, pageSize, totalCount) = paging.Page(rows, total, static item => [item.TenantName]);
        return new ListTenantsResponse(items, nextCursor, hasMore, pageSize, totalCount);
    }
}
