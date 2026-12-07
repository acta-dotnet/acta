using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>POST /tenants: registers a tenant, or returns the existing one, by its canonical key.</summary>
internal static class RegisterTenantEndpoint
{
    public static void Map(RouteGroupBuilder controls) =>
        controls
            .MapPost("/tenants", async Task<IResult> (HttpContext http, IJobs jobs, CancellationToken ct) =>
            {
                var (request, bodyError) = await ControlEndpointValidation.ReadJsonBodyAsync(
                    http,
                    ActaApiJsonContext.Relaxed.RegisterTenantRequest,
                    required: true,
                    ct
                );
                if (bodyError is not null)
                {
                    return bodyError;
                }

                var tenantName = request?.TenantName?.Trim();
                if (string.IsNullOrEmpty(tenantName))
                {
                    return ControlEndpointValidation.Problem(
                        StatusCodes.Status400BadRequest,
                        "Invalid tenant request.",
                        "tenantName is required."
                    );
                }

                if (
                    ControlEndpointValidation.ValidateLength(
                        request!.DisplayName,
                        "displayName",
                        HttpBoundaryValidation.TenantDisplayNameMaxLength
                    ) is
                    { } displayNameError
                )
                {
                    return displayNameError;
                }
                if (
                    ControlEndpointValidation.ValidateLength(
                        request.Description,
                        "description",
                        HttpBoundaryValidation.TenantDescriptionMaxLength
                    ) is
                    { } descriptionError
                )
                {
                    return descriptionError;
                }

                try
                {
                    var canonicalTenantName = HttpBoundaryValidation.CanonicalizeName(
                        tenantName,
                        nameof(tenantName),
                        HttpBoundaryValidation.ExtendedNameMaxLength,
                        reserveSystem: true
                    );
                    var response = await jobs.AsOperator(http)
                        .Tenants.RegisterAsync(canonicalTenantName, request.DisplayName, request.Description, ct);
                    return RouteTable.Json(response, ActaApiResponseJsonContext.Relaxed.RegisterTenantResponse);
                }
                catch (ArgumentException ex)
                {
                    return ControlEndpointValidation.Problem(StatusCodes.Status400BadRequest, "Invalid tenant request.", ex.Message);
                }
            })
            .WithMetadata(new ActaOperationAttribute("registerTenant", ActaPermissions.Admin))
            // RegisterAsync is insert-or-get and succeeds either way, so the status is 200 for both and the
            // body's action says which: applied for a tenant it created, already-in-state for one that was there.
            .WithSummary("Register a tenant, or return the existing one")
            // The body is read manually rather than bound, so the document only learns its shape here.
            .AcceptsJson<RegisterTenantRequest>()
            .Produces<RegisterTenantResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
}
