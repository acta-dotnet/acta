using System.Text;
using Acta.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.Dashboard;

/// <summary>
/// Maps the embedded Acta dashboard together with the operator API of Acta.AspNetCore. The package ships no
/// authentication: hook <c>RequireAuthorization</c> through the configure callback.
/// </summary>
public static class ActaDashboardEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the embedded dashboard (HTML, hashed assets, SPA fallback) and its API under
    /// <paramref name="pattern"/>. Index pages serve with <c>no-cache</c>, hashed assets as
    /// immutable, and API responses with <c>no-store</c>.
    /// </summary>
    public static RouteGroupBuilder MapActa(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/acta",
        Action<ActaDashboardOptions>? configure = null
    )
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(pattern);
        var options = new ActaDashboardOptions();
        configure?.Invoke(options);

        var group = ActaEndpointRouteBuilderExtensions.MapMount(
            endpoints,
            pattern,
            ActaEndpointRouteBuilderExtensions.DashboardApiPrefix,
            options
        );

        // Rooted, so it composes with the request's path base; a pattern written without the
        // leading slash is a valid route but not a valid path segment.
        var basePath = pattern.Trim('/') is { Length: > 0 } trimmed ? "/" + trimmed : "";
        group.MapGetPage("", http => ServeIndex(http, options, basePath));
        group.MapGetPage("/assets/{**assetPath}", http => ServeAsset("assets/" + RouteValue(http, "assetPath"), options));
        group.MapAnyPage("/{**" + ActaEndpointRouteBuilderExtensions.CatchAllRouteValue + "}", http =>
            ActaEndpointRouteBuilderExtensions.IsUnknownEndpoint(
                http.Request,
                RouteValue(http, ActaEndpointRouteBuilderExtensions.CatchAllRouteValue)
            )
                ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown endpoint.")
                : ServeIndex(http, options, basePath)
        );

        options.ConfigureEndpoints?.Invoke(group);
        return group;
    }

    private static string RouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) && value is string text ? text : "";

    // The base href carries the request's path base in front of the mount pattern: behind a reverse
    // proxy that strips a prefix, UsePathBase puts it back on the request, and relative asset URLs in
    // the page must resolve under it.
    private static IResult ServeIndex(HttpContext http, ActaDashboardOptions options, string basePath)
    {
        // Escaped as a URI component: a path base taken from a forwarded-prefix header is request input
        // and lands inside an attribute.
        var baseHref = http.Request.PathBase.Add(basePath).ToUriComponent();
        if (options.UseViteDevServer)
        {
            var dev = DevIndex(options.ViteDevServerUrl, baseHref);
            return Headers(Results.Text(dev, "text/html; charset=utf-8"), options, isIndex: true, isDev: true);
        }

        var bytes = EmbeddedDashboardAssets.Read("index.html");
        if (bytes is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Dashboard assets are not embedded in this build.",
                detail: "Rebuild with Node.js 20.19+ or 22.12+ on PATH (the build runs npm automatically), or run npm ci && npm run build in src/Acta.Dashboard/DashboardApp. API endpoints are unaffected."
            );
        }

        var html = Encoding
            .UTF8.GetString(bytes)
            .Replace("<head>", $"<head><base href=\"{baseHref}/\">", StringComparison.OrdinalIgnoreCase);
        return Headers(Results.Text(html, "text/html; charset=utf-8"), options, isIndex: true, isDev: false);
    }

    private static IResult ServeAsset(string path, ActaDashboardOptions options)
    {
        var bytes = EmbeddedDashboardAssets.Read(path);
        if (bytes is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Asset not found.");
        }

        var dot = path.LastIndexOf('.');
        var contentType = (dot < 0 ? "" : path[dot..].ToLowerInvariant()) switch
        {
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream",
        };
        return Headers(Results.Bytes(bytes, contentType), options, isIndex: false, isDev: false);
    }

    private static DashboardFileWithHeaders Headers(IResult inner, ActaDashboardOptions options, bool isIndex, bool isDev) =>
        new DashboardFileWithHeaders(inner, options, isIndex, isDev);

    private static string DevIndex(string viteOrigin, string basePath) =>
        $"""
            <!doctype html>
            <html lang="en">
            <head><base href="{basePath}/"><meta charset="utf-8"><title>Acta</title></head>
            <body>
            <div id="app"></div>
            <script type="module" src="{viteOrigin}/src/main.ts"></script>
            </body>
            </html>
            """;

    /// <summary>
    /// Wraps a result to stamp cache and security headers after the endpoint resolves. The Vite host page relaxes CSP for
    /// the dev server's inline module loader and websocket.
    /// </summary>
    private sealed class DashboardFileWithHeaders(IResult inner, ActaDashboardOptions options, bool isIndex, bool isDev) : IResult
    {
        private const string ProductionCsp =
            "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; "
            + "connect-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'";

        public Task ExecuteAsync(HttpContext httpContext)
        {
            var headers = httpContext.Response.Headers;
            headers.CacheControl = isIndex ? "no-cache" : "public, max-age=31536000, immutable";
            if (options.Advanced.AddSecurityHeaders)
            {
                headers["X-Content-Type-Options"] = "nosniff";
                headers["Referrer-Policy"] = "no-referrer";
                if (isDev)
                {
                    var vite = options.ViteDevServerUrl;
                    var ws = vite.Replace("http://", "ws://", StringComparison.Ordinal)
                        .Replace("https://", "wss://", StringComparison.Ordinal);
                    headers["Content-Security-Policy"] =
                        $"default-src 'self'; script-src 'self' 'unsafe-inline' {vite}; style-src 'self' 'unsafe-inline' {vite}; "
                        + $"img-src 'self' data:; connect-src 'self' {vite} {ws}; object-src 'none'; base-uri 'self'";
                }
                else
                {
                    headers["X-Frame-Options"] = "DENY";
                    headers["Content-Security-Policy"] = ProductionCsp;
                }
            }

            return inner.ExecuteAsync(httpContext);
        }
    }
}
