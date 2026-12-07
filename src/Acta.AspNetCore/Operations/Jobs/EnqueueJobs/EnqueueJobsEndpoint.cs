using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// POST /jobs/batch: atomic batch enqueue via IJobs.EnqueueJobsAsync. Every item is validated and normalized before
/// dispatch; a namespace, definition, or tenant guard rejection surfaces as EnqueueRejectedException (409).
/// </summary>
internal static class EnqueueJobsEndpoint
{
    private const int MaxBatchSize = 1000;

    public static void Map(RouteGroupBuilder controls) =>
        controls
            .MapPost("/jobs/batch", async Task<IResult> (HttpContext http, IJobs jobs, CancellationToken ct) =>
            {
                var (body, error) = await ControlEndpointValidation.ReadJsonBodyAsync(
                    http,
                    ActaApiJsonContext.ForPayloadEnvelope(envelopeDepth: 4).EnqueueJobsRequest,
                    required: true,
                    ct
                );
                if (error is not null)
                {
                    return error;
                }

                if (body!.Jobs is not { Count: > 0 } items)
                {
                    return ControlEndpointValidation.Problem(
                        StatusCodes.Status400BadRequest,
                        "Invalid request.",
                        "jobs is required and must contain at least one job."
                    );
                }

                if (items.Count > MaxBatchSize)
                {
                    return ControlEndpointValidation.Problem(
                        StatusCodes.Status400BadRequest,
                        "Invalid request.",
                        $"jobs contains {items.Count} items, over the {MaxBatchSize}-job batch limit."
                    );
                }

                var requests = new Acta.EnqueueJobRequest[items.Count];
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    if (item is null || string.IsNullOrWhiteSpace(item.JobNamespace) || string.IsNullOrWhiteSpace(item.JobName))
                    {
                        return ControlEndpointValidation.Problem(
                            StatusCodes.Status400BadRequest,
                            "Invalid request.",
                            $"jobs[{i}] requires jobNamespace and jobName."
                        );
                    }

                    JobPayload input;
                    try
                    {
                        input = item.Input?.ToPayload($"jobs[{i}].input") ?? JobPayload.None;
                    }
                    catch (InvalidControlException ex)
                    {
                        return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, ex.Title, ex.Message);
                    }

                    requests[i] = new Acta.EnqueueJobRequest(
                        JobNamespace: item.JobNamespace,
                        JobName: item.JobName,
                        Input: input,
                        IdempotencyKey: item.IdempotencyKey,
                        CorrelationKey: item.CorrelationKey,
                        Priority: item.Priority,
                        NextRunAtUtc: item.NextRunAtUtc is { } nextRun ? ControlEndpointValidation.Instant(nextRun).UtcDateTime : null,
                        DelaySeconds: item.DelaySeconds,
                        TenantName: item.TenantName,
                        Lane: item.Lane,
                        ConcurrencyKey: item.ConcurrencyKey,
                        Tags: item.Tags
                    );
                }

                try
                {
                    var outcome = await jobs.AsOperator(http).EnqueueJobsAsync(requests, ct);
                    return RouteTable.Json(outcome, ActaApiResponseJsonContext.Relaxed.EnqueueJobsResponse, StatusCodes.Status200OK);
                }
                catch (Exception ex) when (ex is ArgumentException or DuplicateIdempotencyKeyInBatchException)
                {
                    return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, "Invalid request.", ex.Message);
                }
            })
            .WithMetadata(new ActaOperationAttribute("enqueueJobs", ActaPermissions.Enqueue))
            .WithSummary("Enqueue a batch of jobs atomically")
            .AcceptsJson<EnqueueJobsRequest>()
            .Produces<EnqueueJobsResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
}
