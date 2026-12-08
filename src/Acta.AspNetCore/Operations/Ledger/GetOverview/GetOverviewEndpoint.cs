using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>GET /overview: the ledger's health counters, each worker judged by its own expiry.</summary>
internal static class GetOverviewEndpoint
{
    public static void Map(RouteGroupBuilder reads) =>
        reads
            .MapGetRoute("/overview", static (HttpContext http, IJobs jobs, CancellationToken ct) =>
            {
                var query = QueryReader.Bind(http.Request, static query => new GetOverviewQuery(JobNamespace: query.Text("jobNamespace")));
                return RouteTable.Run(async () =>
                    RouteTable.Json(await jobs.Ledger.GetOverviewAsync(query, ct), ActaApiResponseJsonContext.Relaxed.GetOverviewResponse)
                );
            })
            .WithMetadata(new ActaOperationAttribute("getOverview", ActaPermissions.Read))
            .WithSummary("Read the ledger's health-overview counters")
            .Produces<GetOverviewResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithQueryParameters([
                new QueryParameterDoc("jobNamespace", QueryParameterKind.String, "Scope the overview to one namespace; omit for all."),
            ]);
}
