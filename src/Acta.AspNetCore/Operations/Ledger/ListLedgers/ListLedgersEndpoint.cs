using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// GET /ledgers: the ledgers a caller can ask this host about, which are its own and each one a line gave an API URL.
/// It is about the host, so it takes no <c>X-Acta-Ledger</c> header and is never sent on. Under
/// <see cref="ActaEndpointOptions.RequirePermissions"/> a ledger the caller may not read is left out, so a page may hold
/// fewer items than its size.
/// </summary>
internal static class ListLedgersEndpoint
{
    private static readonly string[] Read = [ActaPermissions.Read];

    public static void Map(RouteGroupBuilder api, ActaEndpointOptions options) =>
        api.MapGet("/ledgers", (HttpContext http, IJobs jobs, CancellationToken ct) => RouteTable.Run(async () =>
                {
                    var query = QueryReader.Bind(http.Request, static query => new ListLedgersQuery(
                        PageSize: query.Int("pageSize"),
                        Cursor: query.Text("cursor")
                    ));
                    var page = await jobs.Ledger.ListAsync(query, ct);
                    var items = new List<ListLedgersItem>(page.Items.Count);
                    foreach (var ledger in page.Items)
                    {
                        // A line with no URL is reached by its database, which no request to this API is.
                        if (
                            (ledger.IsHome || ledger.ApiUrl is not null)
                            && (!options.RequirePermissions || (await PermissionFilter.HeldAsync(http, ledger.LedgerName, Read)).Count > 0)
                        )
                        {
                            items.Add(ledger);
                        }
                    }

                    return Results.Json(page with { Items = items }, ActaApiJsonContext.Relaxed.ListLedgersResponse);
                }))
            .WithMetadata(new ActaOperationAttribute("listLedgers", ActaPermissions.Read))
            .WithSummary("List the ledgers this host answers for")
            .Produces<ListLedgersResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithQueryParameters([.. QueryParameterDocExtensions.PagingCore]);
}
