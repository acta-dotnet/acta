using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>GET /jobs/{jobRef}/detail: the job screen in one request, composed by <see cref="GetJobDetailResponse"/>.</summary>
internal static class GetJobDetailEndpoint
{
    public static void Map(RouteGroupBuilder reads) =>
        reads.MapDetail(
            "/jobs/{jobRef}/detail",
            new("getJobDetail", ActaPermissions.Read),
            "Read everything the job's page shows, in one answer",
            "Job",
            ActaApiJsonContext.Relaxed.GetJobDetailResponse,
            static async (http, call) =>
            {
                var job = RouteKeys.Job(http);
                var snapshot = await call.Jobs.GetAsync(job, call.Ct) ?? throw new TargetNotFoundException("Job", job.NotFoundHint());
                return await GetJobDetailResponse.ComposeAsync(call.Jobs, call.Operations, snapshot, call.Ct);
            }
        );
}
