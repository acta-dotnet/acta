using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>GET /jobs/{jobRef}/detail: the job screen in one request, composed by <see cref="GetJobDetailResponse"/>.</summary>
internal static class GetJobDetailEndpoint
{
    public static void Map(RouteGroupBuilder reads) =>
        reads
            .MapGet(
                "/jobs/{jobRef}/detail",
                async Task<IResult> (string jobRef, IJobs jobs, IActaOperations operations, CancellationToken ct) =>
                {
                    if (!JobRef.TryParse(jobRef, out var parsed))
                    {
                        return RefSegment.Malformed("jobRef", "job");
                    }

                    var lookup = JobLookup.ByRef(parsed);
                    var snapshot = await jobs.GetAsync(lookup, ct);
                    if (snapshot is null)
                    {
                        return RouteTable.NotFound("Job", lookup.NotFoundHint());
                    }

                    var detail = await GetJobDetailResponse.ComposeAsync(jobs, operations, snapshot, ct);
                    return Results.Json(detail, ActaApiJsonContext.Relaxed.GetJobDetailResponse);
                }
            )
            .WithMetadata(new ActaOperationAttribute("getJobDetail", ActaPermissions.Read))
            .WithSummary("Read everything the job's page shows, in one answer")
            .Produces<GetJobDetailResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
}
