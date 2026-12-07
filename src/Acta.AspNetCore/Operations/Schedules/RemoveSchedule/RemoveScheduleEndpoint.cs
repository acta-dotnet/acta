using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// DELETE /schedules/{jobNamespace}/{jobName}/{scheduleName}: hard-delete a runtime dynamic recurring schedule via
/// <see cref="ISchedules.RemoveAsync(ScheduleLookup, string?, CancellationToken)"/>. Code-declared schedules answer 409.
/// </summary>
internal static class RemoveScheduleEndpoint
{
    public static void Map(RouteGroupBuilder controls, ActaEndpointOptions options) =>
        controls
            .MapDelete(
                "/schedules/{jobNamespace}/{jobName}/{scheduleName}",
                async Task<IResult> (HttpContext http, IJobs jobs, CancellationToken ct) =>
                {
                    ScheduleLookup schedule;
                    try
                    {
                        schedule = SchedulesEndpoints.Key(http);
                    }
                    catch (MalformedRouteKeyException ex)
                    {
                        return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, "Invalid route key.", ex.Message);
                    }

                    var rawReason = QueryReader.Bind(http.Request, static query => query.Text("reasonMessage"));
                    var reason = string.IsNullOrWhiteSpace(rawReason) ? null : rawReason.Trim();
                    if (reason is not null && ControlEndpointValidation.ValidateReasonLength(reason, options) is { } reasonError)
                    {
                        return reasonError;
                    }

                    return await jobs.ControlAsOperatorAsync(
                        http,
                        "Invalid schedule request.",
                        ActaApiResponseJsonContext.Relaxed.RemoveScheduleResponse,
                        acting => acting.Schedules.RemoveAsync(schedule, reason, ct)
                    );
                }
            )
            .WithMetadata(new ActaOperationAttribute("removeSchedule", ActaPermissions.Control))
            .WithSummary("Remove a runtime dynamic recurring schedule")
            .WithQueryParameters([
                new QueryParameterDoc(
                    "reasonMessage",
                    QueryParameterKind.String,
                    "Why the operator removed this schedule, recorded on the schedule.removed event."
                ),
            ])
            .Produces<RemoveScheduleResponse>(StatusCodes.Status200OK)
            .Produces<RemoveScheduleResponse>(StatusCodes.Status404NotFound)
            .Produces<RemoveScheduleResponse>(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
}
