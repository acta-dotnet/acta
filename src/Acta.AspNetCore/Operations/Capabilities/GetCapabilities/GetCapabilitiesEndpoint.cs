using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.AspNetCore;

/// <summary>
/// GET /capabilities: answers <see cref="GetCapabilitiesResponse"/> from this host's options, its provider and the ledger
/// it holds. It reads no database itself, but judging an <c>X-Acta-Ledger</c> name can read the ledger row first, which
/// is its 503. It is the one read a named ledger and a hub answer with no <c>X-Acta-Ledger</c> header, since a caller
/// asks it to learn the name.
/// </summary>
internal static class GetCapabilitiesEndpoint
{
    public const string OperationId = "getCapabilities";

    public static void Map(RouteGroupBuilder reads, ActaEndpointOptions options) =>
        reads
            .MapGetRoute("/capabilities", async (HttpContext http, IJobs jobs, CancellationToken _) =>
            {
                var version = typeof(IJobs).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? typeof(IJobs).Assembly.GetName().Version?.ToString()
                    ?? "unknown";
                // The configured Acta schema qualifies the operator views the dashboard's Copy-SQL emits.
                // Resolved optionally so a host that maps the API without a registered provider still answers
                // (the provider package registers SqlProviderOptions); the default matches the option default.
                // A hub has neither a provider nor a schema.
                var schema = jobs.Provider is null ? null : http.RequestServices.GetService<SqlProviderOptions>()?.Schema ?? "acta";
                var body = new GetCapabilitiesResponse(
                    ControlsEnabled: options.EnableControls,
                    EngineVersion: version,
                    Provider: jobs.Provider is { } provider ? ProviderCode(provider) : null,
                    Schema: schema,
                    ConfirmationHeader: options.Advanced.ControlConfirmationHeaderName,
                    // Without RequirePermissions no policy exists to ask, and every route serves whoever reaches it. With it,
                    // the answer is what the caller holds on this host's own ledger, whether or not the request named it.
                    Permissions: options.RequirePermissions
                        ? await PermissionFilter.HeldAsync(http, jobs.Ledger.Current?.LedgerName, PermissionFilter.Permissions)
                        : PermissionFilter.Permissions,
                    Ledger: jobs.Ledger.Current
                );
                return RouteTable.Json(body, ActaApiResponseJsonContext.Relaxed.GetCapabilitiesResponse);
            })
            .WithMetadata(new ActaOperationAttribute(OperationId, ActaPermissions.Read))
            .WithSummary("Read this host's API capabilities")
            .Produces<GetCapabilitiesResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    /// <summary>The provider's code on the wire: the dialect token its SQL files carry.</summary>
    internal static string ProviderCode(DbProvider provider) =>
        provider switch
        {
            DbProvider.Unspecified => "unspecified",
            DbProvider.SqlServer => "mssql",
            DbProvider.Postgres => "pg",
            DbProvider.Sqlite => "sqlite",
            _ => "unknown",
        };
}
