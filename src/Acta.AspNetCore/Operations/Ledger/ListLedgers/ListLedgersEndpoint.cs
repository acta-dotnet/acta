using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// GET /ledgers: the ledgers a caller can ask this host about, which are its own and each one a line gave an API URL.
/// It is about the host, so it takes no <c>X-Acta-Ledger</c> header and is never sent on. Under
/// <see cref="ActaEndpointOptions.RequirePermissions"/> a ledger the caller may not read is left out. A page may hold
/// fewer items than its size, and its cursor names a ledger it shows, so a ledger left out is named nowhere.
/// </summary>
internal static class ListLedgersEndpoint
{
    public const string OperationId = "listLedgers";

    private static readonly string[] Read = [ActaPermissions.Read];

    public static void Map(RouteGroupBuilder api, ActaEndpointOptions options) =>
        api.MapGet("/ledgers", (HttpContext http, IJobs jobs, CancellationToken ct) => RouteTable.Run(async () =>
                {
                    var query = QueryReader.Bind(http.Request, static query => new ListLedgersQuery(
                        PageSize: query.Int("pageSize"),
                        Cursor: query.Text("cursor")
                    ));
                    var page = await jobs.Ledger.ListAsync(query, ct);
                    var size = page.PageSize;
                    while (true)
                    {
                        var items = new List<ListLedgersItem>(page.Items.Count);
                        var last = -1;
                        for (var at = 0; at < page.Items.Count; at++)
                        {
                            // A line with no URL is reached by its database, which no request to this API is.
                            var ledger = page.Items[at];
                            if (
                                (ledger.IsHome || ledger.ApiUrl is not null)
                                && (
                                    !options.RequirePermissions
                                    || (await PermissionFilter.HeldAsync(http, ledger.LedgerName, Read)).Count > 0
                                )
                            )
                            {
                                items.Add(ledger);
                                last = at;
                            }
                        }

                        // A cursor names the last ledger of its page. A page that shows none gives way to the next, and one
                        // that ends on a ledger left out is asked again up to the last one shown.
                        if (page.HasMore && last < 0)
                        {
                            query = query with { Cursor = page.NextCursor };
                            page = await jobs.Ledger.ListAsync(query, ct);
                            continue;
                        }

                        if (page.HasMore && last < page.Items.Count - 1)
                        {
                            page = await jobs.Ledger.ListAsync(query with { PageSize = last + 1 }, ct);
                        }

                        return RouteTable.Json(
                            page with
                            {
                                Items = items,
                                PageSize = size,
                            },
                            ActaApiResponseJsonContext.Relaxed.ListLedgersResponse
                        );
                    }
                }))
            .WithMetadata(new ActaOperationAttribute(OperationId, ActaPermissions.Read))
            .WithSummary("List the ledgers this host answers for")
            .Produces<ListLedgersResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithQueryParameters([.. QueryParameterDocExtensions.PagingCore]);
}
