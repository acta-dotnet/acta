using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.AspNetCore;

/// <summary>
/// PUT /schedules/{jobNamespace}/{jobName}/{scheduleName}: create or update a runtime dynamic recurring schedule via
/// <see cref="ISchedules.UpsertAsync(ScheduleLookup, Acta.UpsertScheduleRequest, CancellationToken)"/>.
/// </summary>
internal static class UpsertScheduleEndpoint
{
    public static void Map(RouteGroupBuilder controls, ActaEndpointOptions options) =>
        controls
            .MapPut(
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

                    var maxJsonDepth = JobPayload.MaxJsonDepth(http.RequestServices?.GetService<IJobPayloadSerializerRegistry>());
                    var (body, error) = await ControlEndpointValidation.ReadJsonBodyAsync(
                        http,
                        ActaApiJsonContext.ForPayloadDepth(maxJsonDepth).UpsertScheduleRequest,
                        required: true,
                        ct
                    );
                    if (error is not null)
                    {
                        return error;
                    }

                    var reason = string.IsNullOrWhiteSpace(body!.ReasonMessage) ? null : body.ReasonMessage.Trim();
                    if (reason is not null && ControlEndpointValidation.ValidateReasonLength(reason, options) is { } reasonError)
                    {
                        return reasonError;
                    }

                    JobPayload? input = null;
                    if (body.Input is { } envelope)
                    {
                        try
                        {
                            input = envelope.ToPayload("input", maxJsonDepth);
                        }
                        catch (InvalidControlException ex)
                        {
                            return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, ex.Title, ex.Message);
                        }
                    }

                    var request = new Acta.UpsertScheduleRequest(
                        Expression: body.Expression,
                        Calendar: body.Calendar,
                        TimeZoneId: body.TimeZoneId,
                        MisfireStrategy: body.MisfireStrategy ?? MisfireStrategyCode.Skip,
                        MaxOutstanding: body.MaxOutstanding ?? 1,
                        FullBehavior: body.FullBehavior ?? ScheduleFullBehaviorCode.Wait,
                        ExpireAfter: body.ExpireAfterSeconds is { } expireSeconds ? TimeSpan.FromSeconds(expireSeconds) : null,
                        ExpireAction: body.ExpireAction,
                        Availability: body.Availability,
                        StartAtUtc: body.StartAtUtc is { } start ? ControlEndpointValidation.Instant(start) : null,
                        EndBeforeUtc: body.EndBeforeUtc is { } end ? ControlEndpointValidation.Instant(end) : null,
                        Description: body.Description,
                        TenantName: body.TenantName,
                        Input: input,
                        ReasonMessage: reason
                    );

                    try
                    {
                        var response = await jobs.AsOperator(http).Schedules.UpsertAsync(schedule, request, ct);
                        if (response.Action == ControlAction.Applied)
                        {
                            http.Response.Headers.Location = $"{http.Request.PathBase}{http.Request.Path}";
                            return RouteTable.Json(
                                response,
                                ActaApiResponseJsonContext.Relaxed.UpsertScheduleResponse,
                                statusCode: response.Created ? StatusCodes.Status201Created : StatusCodes.Status200OK
                            );
                        }

                        return RouteTable.Control(response, ActaApiResponseJsonContext.Relaxed.UpsertScheduleResponse);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidQueryException)
                    {
                        return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, "Invalid schedule request.", ex.Message);
                    }
                }
            )
            .WithMetadata(new ActaOperationAttribute("upsertSchedule", ActaPermissions.Control))
            .WithSummary("Create or update a runtime dynamic recurring schedule")
            .AcceptsJson<UpsertScheduleRequest>()
            .WithMetadata(
                new ResponseHeaderDoc("Location", "The schedule's URL under this mount on 201 Created (inserted) or 200 OK (updated).")
            )
            .Produces<UpsertScheduleResponse>(StatusCodes.Status201Created)
            .Produces<UpsertScheduleResponse>(StatusCodes.Status200OK)
            .Produces<UpsertScheduleResponse>(StatusCodes.Status404NotFound)
            .Produces<UpsertScheduleResponse>(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
}
