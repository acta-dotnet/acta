using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Acta.AspNetCore;

/// <summary>
/// The check behind <see cref="ActaEndpointOptions.RequirePermissions"/>: each request is authorized against the host's
/// policy named for its operation's permission. Acta evaluates the policy in its own endpoint filter, so metadata the
/// routes inherit from the host, an <c>AllowAnonymous</c> included, cannot switch the check off.
/// </summary>
internal static class PermissionFilter
{
    internal static readonly string[] Permissions =
    [
        ActaPermissions.Read,
        ActaPermissions.Enqueue,
        ActaPermissions.Control,
        ActaPermissions.Admin,
    ];

    /// <summary>
    /// The principal the request carried before the check authenticated it for its route, kept for the capabilities read.
    /// Its presence says the mount's own check is asking a policy.
    /// </summary>
    internal static readonly object CallerKey = new();

    /// <summary>Attaches the check to the mount; throws unless the host defines a policy for every permission.</summary>
    public static void Attach(RouteGroupBuilder group, IServiceProvider services)
    {
        // The evaluator is asked for, not built: building it builds the host's authorization handlers, and a scoped one
        // cannot come from the root provider.
        if (
            services.GetService<IAuthorizationPolicyProvider>() is not { } provider
            || services.GetService<IServiceProviderIsService>()?.IsService(typeof(IPolicyEvaluator)) != true
        )
        {
            throw new InvalidOperationException(
                "RequirePermissions needs the host's authorization services: call AddAuthorization and define a policy for each of "
                    + $"{string.Join(", ", Permissions)}."
            );
        }

        foreach (var permission in Permissions)
        {
            // Mapping is synchronous, and a policy provider answers from memory.
            if (provider.GetPolicyAsync(permission).GetAwaiter().GetResult() is null)
            {
                throw new InvalidOperationException(
                    $"RequirePermissions needs an authorization policy named '{permission}'; define one for each of "
                        + $"{string.Join(", ", Permissions)}."
                );
            }
        }

        group.AddEndpointFilter(CheckAsync);
    }

    private static async ValueTask<object?> CheckAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Items[CallerKey] = http.User;
        try
        {
            return await CheckRouteAsync(context, next);
        }
        finally
        {
            // Gone with the check, so a pipeline run again on this request, as for an error page, carries no mark of it.
            http.Items.Remove(CallerKey);
        }
    }

    private static async ValueTask<object?> CheckRouteAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;

        // A route of the API names its permission; what else the mount serves is the dashboard's pages, which read.
        var operation = http.GetEndpoint()?.Metadata.GetMetadata<ActaOperationAttribute>();
        var permission = operation?.Permission ?? ActaPermissions.Read;
        var (policy, authorization) = await EvaluateAsync(http, permission);
        if (authorization.Succeeded)
        {
            return await next(context);
        }

        if (authorization.Forbidden)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Permission denied.",
                detail: $"This operation needs the {permission} permission."
            );
        }

        // No credential the policy accepts. The host's scheme writes the challenge, so a client that authenticates in a
        // second step, or whose token has expired, reads from WWW-Authenticate what to send.
        var schemes = policy.AuthenticationSchemes;
        if (
            schemes.Count == 0
            && http.RequestServices.GetService<IAuthenticationSchemeProvider>() is { } provider
            && await provider.GetDefaultChallengeSchemeAsync() is { } fallback
        )
        {
            schemes = [fallback.Name];
        }

        foreach (var scheme in schemes)
        {
            await http.ChallengeAsync(scheme);
        }

        // A scheme that sends a browser to a login page does so only for a dashboard page. An API route answers 401
        // whatever status the challenge set, without its Location, and so does a call the catch-all would answer as an
        // unknown endpoint, such as a control this mount does not map; with no scheme to challenge, the 401 is all there
        // is to answer.
        var api =
            operation is not null
            || http.GetRouteValue(ActaEndpointRouteBuilderExtensions.CatchAllRouteValue) is string path
                && ActaEndpointRouteBuilderExtensions.IsUnknownEndpoint(http.Request, path);
        var response = http.Response;
        if ((api || schemes.Count == 0) && !response.HasStarted)
        {
            response.Headers.Remove(HeaderNames.Location);
            response.StatusCode = StatusCodes.Status401Unauthorized;
        }

        return Results.Empty;
    }

    /// <summary>
    /// Those of <paramref name="permissions"/> whose policy this request's caller satisfies for <paramref name="ledger"/>,
    /// in the order given. Each probe runs on an isolated <see cref="DefaultHttpContext"/> carrying the caller's request
    /// metadata and <c>X-Acta-Ledger</c> set to <paramref name="ledger"/> (or absent when null), starting from the
    /// pre-check principal with <see cref="CallerKey"/> omitted so the live <paramref name="http"/> is never mutated.
    /// </summary>
    public static Task<IReadOnlyList<string>> HeldAsync(HttpContext http, string? ledger, IReadOnlyList<string> permissions)
    {
        var caller = http.Items[CallerKey] as System.Security.Claims.ClaimsPrincipal ?? http.User;
        var probe = CreateProbeContext(http, ledger);
        var accessor = http.RequestServices.GetService<IHttpContextAccessor>();
        if (accessor is null)
        {
            return EvaluateAllAsync(probe, caller, permissions);
        }

        if (accessor is HttpContextAccessor)
        {
            // ASP.NET Core's HttpContextAccessor nulls the current AsyncLocal holder's Context on reassignment, which
            // would clear HttpContext for the live request once this async call returns. Suppressing ExecutionContext
            // flow into a fresh Task isolates the probe holder while preserving tracing and culture context.
            var activity = System.Diagnostics.Activity.Current;
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            var uiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(async () =>
                {
                    System.Diagnostics.Activity.Current = activity;
                    System.Globalization.CultureInfo.CurrentCulture = culture;
                    System.Globalization.CultureInfo.CurrentUICulture = uiCulture;
                    accessor.HttpContext = probe;
                    try
                    {
                        return await EvaluateAllAsync(probe, caller, permissions);
                    }
                    finally
                    {
                        accessor.HttpContext = null;
                    }
                });
            }
        }

        return EvaluateWithCustomAccessorAsync(accessor, probe, caller, permissions);
    }

    private static async Task<IReadOnlyList<string>> EvaluateWithCustomAccessorAsync(
        IHttpContextAccessor accessor,
        DefaultHttpContext probe,
        System.Security.Claims.ClaimsPrincipal caller,
        IReadOnlyList<string> permissions
    )
    {
        var previous = accessor.HttpContext;
        accessor.HttpContext = probe;
        try
        {
            return await EvaluateAllAsync(probe, caller, permissions);
        }
        finally
        {
            accessor.HttpContext = previous;
        }
    }

    private static async Task<IReadOnlyList<string>> EvaluateAllAsync(
        DefaultHttpContext probe,
        System.Security.Claims.ClaimsPrincipal caller,
        IReadOnlyList<string> permissions
    )
    {
        var held = new List<string>(permissions.Count);
        foreach (var permission in permissions)
        {
            probe.User = caller;
            try
            {
                if ((await EvaluateAsync(probe, permission)).Authorization.Succeeded)
                {
                    held.Add(permission);
                }
            }
            // A policy whose scheme fails to run is not held: its own routes answer that failure, and the other
            // permissions still answer for the dashboard's gates.
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Not held.
            }
        }

        return held;
    }

    private static DefaultHttpContext CreateProbeContext(HttpContext http, string? ledger)
    {
        var probe = new DefaultHttpContext { RequestServices = http.RequestServices, RequestAborted = http.RequestAborted };
        probe.Request.Method = http.Request.Method;
        probe.Request.Scheme = http.Request.Scheme;
        probe.Request.Host = http.Request.Host;
        probe.Request.PathBase = http.Request.PathBase;
        probe.Request.Path = http.Request.Path;
        probe.Request.QueryString = http.Request.QueryString;
        foreach (var header in http.Request.Headers)
        {
            if (!string.Equals(header.Key, LedgerSender.LedgerHeader, StringComparison.OrdinalIgnoreCase))
            {
                probe.Request.Headers[header.Key] = header.Value;
            }
        }

        if (ledger is not null)
        {
            probe.Request.Headers[LedgerSender.LedgerHeader] = ledger;
        }

        foreach (var item in http.Items)
        {
            if (!ReferenceEquals(item.Key, CallerKey))
            {
                probe.Items[item.Key] = item.Value;
            }
        }

        foreach (var routeValue in http.Request.RouteValues)
        {
            probe.Request.RouteValues[routeValue.Key] = routeValue.Value;
        }

        probe.SetEndpoint(http.GetEndpoint());
        probe.Connection.RemoteIpAddress = http.Connection.RemoteIpAddress;
        probe.Connection.LocalIpAddress = http.Connection.LocalIpAddress;
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.ITlsConnectionFeature>() is { } tls)
        {
            probe.Features.Set(tls);
        }
        return probe;
    }

    private static async Task<(AuthorizationPolicy Policy, PolicyAuthorizationResult Authorization)> EvaluateAsync(
        HttpContext http,
        string permission
    )
    {
        var policy = await http.RequestServices.GetRequiredService<IAuthorizationPolicyProvider>().GetPolicyAsync(permission)
            ?? throw new InvalidOperationException($"The authorization policy '{permission}' is not defined.");
        var evaluator = http.RequestServices.GetRequiredService<IPolicyEvaluator>();
        var authentication = await evaluator.AuthenticateAsync(policy, http);
        return (policy, await evaluator.AuthorizeAsync(policy, authentication, http, http));
    }
}
