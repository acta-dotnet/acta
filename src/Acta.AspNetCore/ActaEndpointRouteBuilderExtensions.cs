using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Acta.AspNetCore;

/// <summary>
/// Maps the Acta operator API. The package ships no authentication: hook
/// <c>RequireAuthorization</c> through the configure callback.
/// </summary>
public static class ActaEndpointRouteBuilderExtensions
{
    /// <summary>
    /// The API version segment Acta appends to whatever mount pattern the host chooses, so every
    /// operator route reads <c>{mount}/v1/...</c>.
    /// </summary>
    /// <remarks>
    /// The segment is Acta's, not the caller's: a host that mounts at <c>/internal/acta</c> still gets
    /// <c>/internal/acta/api/v1/jobs</c>, so a client written against one deployment reads the same on
    /// the next. Acta owning it is also what makes a later <c>v2</c> Acta's decision rather than a
    /// breaking change every host has to absorb: clients are written against the route shapes, and
    /// without a version segment a new shape cannot be served beside the old one.
    /// </remarks>
    public const string ApiVersionSegment = "/v1";

    /// <summary>
    /// Maps the operator API endpoints (the reads, and the controls, which act only when opted in via
    /// <see cref="ActaEndpointOptions.EnableControls"/>, off by default, and answer 403 otherwise) under
    /// <paramref name="pattern"/> plus <see cref="ApiVersionSegment"/>. The default mount therefore serves
    /// <c>/acta/api/v1/jobs</c>. <c>MapActa</c> of Acta.Dashboard maps the same API beside the dashboard; a
    /// mount is mapped by one of the two, never both.
    /// </summary>
    /// <returns>
    /// The group at <paramref name="pattern"/>, above the version segment: conventions applied to it
    /// (<c>RequireAuthorization</c> and the like) flow to every versioned route beneath.
    /// </returns>
    public static RouteGroupBuilder MapActaApi(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/acta/api",
        Action<ActaEndpointOptions>? configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var options = new ActaEndpointOptions();
        configure?.Invoke(options);

        var group = MapMount(endpoints, pattern, apiPrefix: "", options);
        options.ConfigureEndpoints?.Invoke(group);
        return group;
    }

    // The path segment a dashboard mount puts between itself and the API, so its pages and the API never share a path.
    private const string ApiSegment = "api";

    /// <summary>The prefix a dashboard mount gives the API: <c>{mount}/api/v1/...</c>.</summary>
    internal const string DashboardApiPrefix = "/" + ApiSegment;

    /// <summary>The route value the dashboard's catch-all route binds the rest of the path to.</summary>
    internal const string CatchAllRouteValue = "spaPath";

    /// <summary>
    /// Whether a request the dashboard's catch-all route matched is no page of the dashboard: any method but GET, or a
    /// path under the API's own prefix that no route maps.
    /// </summary>
    internal static bool IsUnknownEndpoint(HttpRequest request, string path) =>
        !HttpMethods.IsGet(request.Method)
        || path.StartsWith(ApiSegment + "/", StringComparison.OrdinalIgnoreCase)
        || path.Equals(ApiSegment, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Maps one mount: the group at <paramref name="pattern"/> with the loopback guard and, where the options ask for it,
    /// the permission check, and under it the API at <paramref name="apiPrefix"/> plus <see cref="ApiVersionSegment"/>.
    /// Both cover what the caller adds to the group afterwards; the caller runs the options' ConfigureEndpoints last.
    /// </summary>
    internal static RouteGroupBuilder MapMount(
        IEndpointRouteBuilder endpoints,
        string pattern,
        string apiPrefix,
        ActaEndpointOptions options
    )
    {
        // Refused before anything is registered, and by the caller's parameter name: MapGroup would name its own, and
        // only after the JSON context had joined the host's resolver chain.
        ArgumentNullException.ThrowIfNull(pattern);
        ValidateOptions(options);
        EnsureActaApiJsonContext(endpoints);

        var group = endpoints.MapGroup(pattern);
        GuardLocalOnly(endpoints, group, options);
        if (options.RequirePermissions)
        {
            PermissionFilter.Attach(group, endpoints.ServiceProvider);
        }
        // The dashboard's mount is the one that puts a prefix before the API; a refused control names the call that mapped it.
        MapApi(group.MapGroup(apiPrefix + ApiVersionSegment), options, apiPrefix.Length == 0 ? nameof(MapActaApi) : "MapActa");
        return group;
    }

    // The versioned API under either mount: the conventions and filters every route shares, then each group's routes.
    private static void MapApi(RouteGroupBuilder api, ActaEndpointOptions options, string mapping)
    {
        // Tags for every endpoint below and the check that each declares its operation, applied at the group so both
        // reach the nested controls group too.
        ActaEndpointIdentity.Apply(api);

        // What any route can answer, declared once: 401 from the permission check or the host's authentication, with no
        // body of Acta's, 403 from the local-only guard, the permission check, the host's authorization, or a control while
        // controls are off, and 500 from the error backstop.
        // The rest a route declares where it is answered: RouteTable's shapes, the body a route reads (AcceptsJson), and
        // the routes of their own shape.
        api.WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status401Unauthorized, typeof(void)));
        api.ProducesProblem(StatusCodes.Status403Forbidden);
        api.ProducesProblem(StatusCodes.Status500InternalServerError);
        api.AddEndpointFilter(ApiFilters.ErrorBackstop);
        api.AddEndpointFilter(ApiFilters.NoStore);
        api.AddEndpointFilter(ApiFilters.DeclaredQuery);

        // The empty-prefix group holds every control route and no read. Its routes are mapped whether or not controls are
        // on, so a client calling one on a read-only host learns why it was refused rather than reading a 404.
        var controls = api.MapGroup("");
        if (options.EnableControls)
        {
            // Every control, whatever its method, is confirmed before its route reads anything.
            controls.AddEndpointFilter(
                async (context, next) => ControlEndpointValidation.CheckConfirmation(context.HttpContext, options) ?? await next(context)
            );
            // The mount's confirmation header, said once for the group so the contract generator can state the rule with it.
            controls.WithMetadata(
                new ControlEndpointDoc(options.Advanced.RequireControlConfirmation ? options.Advanced.ControlConfirmationHeaderName : null)
            );
        }
        else
        {
            var detail = $"Controls are disabled on this host. Set EnableControls = true in the {mapping} options to enable controls.";
            controls.AddEndpointFilter(
                (_, _) =>
                    ValueTask.FromResult<object?>(
                        ControlEndpointValidation.Problem(StatusCodes.Status403Forbidden, "Controls disabled.", detail)
                    )
            );
        }

        // The reads have an empty-prefix group of their own, so the sender can stand last on them without reaching the
        // controls, where it stands after the confirmation or the refusal above: a request this host would refuse for
        // its own ledger is never sent on to another.
        var sender = LedgerSender.Filter(options);
        controls.AddEndpointFilter(sender);
        var reads = api.MapGroup("");
        reads.AddEndpointFilter(sender);

        JobsEndpoints.Map(reads, controls, options);
        WorkersEndpoints.Map(reads);
        NamespacesEndpoints.Map(reads, controls, options);
        TenantsEndpoints.Map(reads, controls, options);
        AlertsEndpoints.Map(reads, controls, options);
        OutboxEndpoints.Map(reads, controls, options);
        DefinitionsEndpoints.Map(reads, controls, options);
        SchedulesEndpoints.Map(reads, controls, options);
        CalendarsEndpoints.Map(reads, controls, options);
        LedgerEndpoints.Map(reads);
        GetCapabilitiesEndpoint.Map(reads, options);
        // About the host, so on the API itself: the sender never sees it.
        ListLedgersEndpoint.Map(api, options);
    }

    private static void EnsureActaApiJsonContext(IEndpointRouteBuilder endpoints)
    {
        var serializerOptions = endpoints.ServiceProvider.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;

        if (!serializerOptions.TypeInfoResolverChain.Contains(ActaApiJsonContext.Relaxed))
        {
            serializerOptions.TypeInfoResolverChain.Insert(0, ActaApiJsonContext.Relaxed);
        }
    }

    private static readonly string[] SafelistedRequestHeaders = ["Accept", "Accept-Language", "Content-Language", "Content-Type", "Range"];

    private static readonly string[] RoutingHeaders = [LedgerSender.LedgerHeader, LedgerSender.ForwardedHeader];

    private static readonly TimeSpan MaxLedgerRequestTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    private static void ValidateOptions(ActaEndpointOptions options)
    {
        if (options.MaxReasonMessageLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ActaEndpointOptions.MaxReasonMessageLength must be >= 1.");
        }

        // The confirmation header shows a request is no cross-site form post only while a page on another origin cannot
        // send it without a preflight, and a browser lets any page set these five.
        var header = options.Advanced.ControlConfirmationHeaderName;
        if (string.IsNullOrWhiteSpace(header) || SafelistedRequestHeaders.Contains(header.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"ActaEndpointOptions.Advanced.ControlConfirmationHeaderName must name a header a cross-site page cannot send without a preflight; '{header}' is not one.",
                nameof(options)
            );
        }

        if (RoutingHeaders.Contains(header.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"ActaEndpointOptions.Advanced.ControlConfirmationHeaderName must not be '{header}': that header says which ledger a request is for.",
                nameof(options)
            );
        }

        if (options.Advanced.LedgerRequestTimeout <= TimeSpan.Zero || options.Advanced.LedgerRequestTimeout > MaxLedgerRequestTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "ActaEndpointOptions.Advanced.LedgerRequestTimeout must be greater than TimeSpan.Zero and at most TimeSpan.FromMilliseconds(int.MaxValue)."
            );
        }

        if (options.Advanced.LedgerHttpHandler is not null)
        {
            ValidateLedgerHttpHandler(options);
        }
    }

    private static void ValidateLedgerHttpHandler(ActaEndpointOptions options)
    {
        var seen = new HashSet<HttpMessageHandler>(ReferenceEqualityComparer.Instance);
        for (var current = options.Advanced.LedgerHttpHandler; current is not null && seen.Add(current); )
        {
            switch (current)
            {
                case SocketsHttpHandler { AllowAutoRedirect: true } or HttpClientHandler { AllowAutoRedirect: true }:
                    throw new ArgumentException(
                        "ActaEndpointOptions.Advanced.LedgerHttpHandler must set AllowAutoRedirect = false so forwarded requests never follow peer redirects.",
                        nameof(options)
                    );
                case SocketsHttpHandler { UseCookies: true } or HttpClientHandler { UseCookies: true }:
                    throw new ArgumentException(
                        "ActaEndpointOptions.Advanced.LedgerHttpHandler must set UseCookies = false so cookies are never shared across forwarded requests.",
                        nameof(options)
                    );
                case DelegatingHandler delegating:
                    current = delegating.InnerHandler;
                    continue;
            }

            break;
        }
    }

    // The loopback guard. LocalOnly = false lifts it only from an endpoint that carries authorization: Acta's permission
    // check, the host's own, or the host's acknowledgment that anonymous remote access is intended. An endpoint with
    // none of them keeps answering local requests only, so an empty ConfigureEndpoints hook exposes nothing.
    private static void GuardLocalOnly(IEndpointRouteBuilder endpoints, RouteGroupBuilder group, ActaEndpointOptions options)
    {
        if (!options.LocalOnly && (options.RequirePermissions || options.Advanced.UnsafeAllowAnonymousRemoteAccess))
        {
            return;
        }

        // Fail closed once all chained conventions (such as .RequireAuthorization() on the returned group) have run,
        // verified during host startup so misconfiguration never reaches EndpointRoutingMiddleware on request #1.
        // Nested RouteGroupBuilders cannot attach a startup pipeline check here, so outer-group authorization
        // (e.g. app.MapGroup("/ops").RequireAuthorization().MapActa(..., o => o.LocalOnly = false)) is honored at
        // runtime by CarriesAuthorization below while an unprotected nested group still fails closed to loopback.
        if (!options.LocalOnly && options.ConfigureEndpoints is null && endpoints is IApplicationBuilder app)
        {
            ((IEndpointConventionBuilder)group).Finally(builder =>
            {
                if (builder.Metadata.OfType<IAllowAnonymous>().Any() || !builder.Metadata.OfType<IAuthorizeData>().Any())
                {
                    throw new InvalidOperationException(
                        "LocalOnly = false removes the loopback guard with no authorization configured. Set RequirePermissions, "
                            + "require authorization on the mapped group (e.g. .RequireAuthorization()), supply ConfigureEndpoints, "
                            + "or acknowledge the exposure with Advanced.UnsafeAllowAnonymousRemoteAccess = true."
                    );
                }
            });

            // Trigger endpoint finalization during host startup (after all Map* calls finish) with zero request-path overhead.
            app.Use(next =>
            {
                foreach (var source in endpoints.DataSources)
                {
                    _ = source.Endpoints;
                }

                return next;
            });
        }

        group.AddEndpointFilter(
            async (context, next) =>
            {
                var http = context.HttpContext;
                if (!options.LocalOnly && CarriesAuthorization(http))
                {
                    return await next(context);
                }

                var connection = http.Connection;
                var remote = connection.RemoteIpAddress;
                // A local peer is loopback, this machine's own address, or no address at all, which a test server,
                // a named pipe, and a Unix socket report alike. Every local peer must also name the host locally, so
                // a reverse proxy on a Unix socket that forwards a public host name is refused, and so is a page that
                // rebinds its own DNS name to 127.0.0.1 and reaches this socket from the operator's browser.
                return
                    (remote is null || IPAddress.IsLoopback(remote) || remote.Equals(connection.LocalIpAddress))
                    && IsLocalHostName(http.Request.Host.Host)
                    ? await next(context)
                    : Results.Problem(
                        statusCode: StatusCodes.Status403Forbidden,
                        title: options.LocalOnly
                            ? "The Acta endpoints are local-only by default. Set LocalOnly = false and add host authorization to expose them remotely."
                            : "This Acta endpoint carries no authorization, so it answers local requests only. Set RequirePermissions, "
                                + "require authorization on the mapped group, or acknowledge the exposure with Advanced.UnsafeAllowAnonymousRemoteAccess."
                    );
            }
        );
    }

    // Authorization the host's middleware enforces on this endpoint: authorize metadata, which RequireAuthorization adds
    // in every form, with no AllowAnonymous over it. The framework refuses to run such an endpoint when the middleware
    // is missing from the pipeline. A fallback policy gets no such check, so it does not count.
    private static bool CarriesAuthorization(HttpContext http) =>
        http.GetEndpoint()?.Metadata is { } metadata
        && metadata.GetMetadata<IAllowAnonymous>() is null
        && metadata.GetMetadata<IAuthorizeData>() is not null;

    private static bool IsLocalHostName(string host) =>
        IPAddress.TryParse(host.Trim('[', ']'), out _)
        || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Tags every operator endpoint by its resource, read from its own route, and refuses one that declares no
/// <see cref="ActaOperationAttribute"/>, the home of its operation id and permission. Without a tag, ASP.NET groups
/// the operations of <c>docs/reference/openapi.json</c> under the entry assembly's name. Endpoint names stay unset:
/// ASP.NET wants them unique across the app, and a host may map the API twice, a read-only mount beside a control one,
/// so the id is the attribute's, the same under any mount.
/// </summary>
internal static class ActaEndpointIdentity
{
    public static void Apply(RouteGroupBuilder group)
    {
        // Add and Finally are explicit IEndpointConventionBuilder members on RouteGroupBuilder.
        var conventions = (IEndpointConventionBuilder)group;
        conventions.Add(builder =>
        {
            if (builder is RouteEndpointBuilder route && Resource(route.RoutePattern) is { } resource)
            {
                route.Metadata.Add(new TagsAttribute(resource));
            }
        });
        // Finally runs after the route's own conventions, so it sees the attribute the route's WithMetadata added.
        conventions.Finally(builder =>
        {
            if (!builder.Metadata.OfType<ActaOperationAttribute>().Any())
            {
                throw new InvalidOperationException(
                    $"The Acta route {(builder as RouteEndpointBuilder)?.RoutePattern.RawText ?? builder.DisplayName} declares no ActaOperationAttribute."
                );
            }
        });
    }

    /// <summary>
    /// The first route segment below Acta's version segment - <c>jobs</c>, <c>schedules</c>,
    /// <c>tenants</c> - so the tag does not move when a host mounts the API somewhere other than
    /// <c>/acta/api</c>.
    /// </summary>
    private static string? Resource(RoutePattern pattern)
    {
        var version = ActaEndpointRouteBuilderExtensions.ApiVersionSegment.Trim('/');
        var below = false;

        foreach (var segment in pattern.PathSegments)
        {
            if (segment.Parts is not [RoutePatternLiteralPart literal])
            {
                continue;
            }

            if (below)
            {
                return char.ToUpperInvariant(literal.Content[0]) + literal.Content[1..];
            }

            below = literal.Content == version;
        }

        return null;
    }
}

/// <summary>
/// Endpoint metadata on every control route: the name of the mount's confirmation header, or null
/// when the mount requires no confirmation. The (test-only) OpenAPI generation states the
/// confirmation rule in the document's introduction with that name, so a document says what a
/// control call needs while the product assembly stays free of any OpenAPI dependency.
/// </summary>
internal sealed class ControlEndpointDoc
{
    public readonly string? ConfirmationHeaderName;

    public ControlEndpointDoc(string? ConfirmationHeaderName)
    {
        this.ConfirmationHeaderName = ConfirmationHeaderName;
    }
}
