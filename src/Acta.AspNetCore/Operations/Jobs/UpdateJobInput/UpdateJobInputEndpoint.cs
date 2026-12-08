using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// PUT /jobs/{jobRef}/input: replace a job's stored input with the body's envelope. A no-input job has nothing to replace
/// (409); an over-size payload surfaces as 413; an in-flight job is rejected (409) by the verb.
/// </summary>
internal static class UpdateJobInputEndpoint
{
    public static void Map(RouteGroupBuilder controls, ActaEndpointOptions options) =>
        controls
            .MapPutRoute("/jobs/{jobRef}/input", async (HttpContext http, IJobs jobs, CancellationToken ct) =>
            {
                if (!JobRef.TryParse(RouteKeys.Value(http, "jobRef"), out var parsed))
                {
                    return RefSegment.Malformed("jobRef", "job");
                }

                var (body, error) = await ControlEndpointValidation.ReadJsonBodyAsync(
                    http,
                    ActaApiJsonContext.ForPayloadEnvelope().UpdateJobInputRequest,
                    required: true,
                    ct
                );
                if (error is not null)
                {
                    return error;
                }

                if (body!.Input is not { } envelope)
                {
                    return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, "Invalid request.", "input is required.");
                }

                JobPayload payload;
                try
                {
                    payload = envelope.ToPayload("input");
                }
                catch (InvalidControlException ex)
                {
                    return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, ex.Title, ex.Message);
                }

                var reason = string.IsNullOrWhiteSpace(body.ReasonMessage) ? null : body.ReasonMessage.Trim();
                if (reason is not null && ControlEndpointValidation.ValidateReasonLength(reason, options) is { } reasonError)
                {
                    return reasonError;
                }

                // The early answer reads no status: an unresolvable ref is NotFound.
                var jobId = (await jobs.GetIdAsync(JobLookup.ByRef(parsed), ct))?.JobId;
                if (jobId is null)
                {
                    return RouteTable.Control(
                        new UpdateJobInputResponse(0, ControlAction.NotFound, null, null),
                        ActaApiResponseJsonContext.Relaxed.UpdateJobInputResponse
                    );
                }

                // A json input replaces any stored format, and the runner decodes by the new id. Bytes keep the
                // job's own binary format, so the handler's deserializer still reads them. A job with no stored input
                // has nothing to replace; the verb refuses it, answering its status and version as IJobs does.
                if (
                    payload.Format.Id != JobPayloadFormat.Json.Id
                    && (await jobs.GetInputAsync(JobLookup.ById(jobId.Value), ct))?.Input is { } stored
                )
                {
                    if (payload.Format.Id != stored.Format.Id)
                    {
                        return ControlEndpointValidation.Problem(
                            StatusCodes.Status400BadRequest,
                            "Format mismatch.",
                            stored.Format.Id == JobPayloadFormat.Json.Id
                                ? "input.base64 replaces only a binary-format input; this job's input format is json."
                                : $"input.formatId must be this job's input format, {stored.Format.Id} ({stored.Format.Name})."
                        );
                    }

                    payload = JobPayload.CopyBytes(stored.Format, payload.Data.Span);
                }

                return await jobs.ControlAsOperatorAsync(
                    http,
                    "Invalid request.",
                    ActaApiResponseJsonContext.Relaxed.UpdateJobInputResponse,
                    acting => acting.UpdateInputAsync(JobLookup.ById(jobId.Value), payload, reason, body.ExpectedVersion, ct)
                );
            })
            .WithMetadata(new ActaOperationAttribute("updateJobInput", ActaPermissions.Control))
            .WithSummary("Replace the stored input of a job that is not executing")
            // The body is read manually rather than bound, so the document only learns its shape here.
            .AcceptsJson<UpdateJobInputRequest>()
            .Produces<UpdateJobInputResponse>(StatusCodes.Status200OK)
            .Produces<UpdateJobInputResponse>(StatusCodes.Status409Conflict)
            .Produces<UpdateJobInputResponse>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
}
