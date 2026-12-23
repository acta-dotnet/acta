using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Acta.AspNetCore;

/// <summary>
/// The filter that settles which ledger a request is for, from its <c>X-Acta-Ledger</c> header read once. A request for
/// this host's own ledger goes on to its route. One for a ledger an <c>AddLedger</c> line gave a URL is sent on to that
/// ledger's API and answered with its answer. The filter runs last on the reads and after the confirmation on the
/// controls, so every check this host makes for its own ledger has passed before anything is sent.
/// </summary>
internal static class LedgerSender
{
    /// <summary>Names the ledger a request is for; on an answer, the ledger this host relayed it from.</summary>
    public const string LedgerHeader = "X-Acta-Ledger";

    /// <summary>
    /// Marks a request one host sent on to another. The host that receives it answers for its own ledger or refuses, so
    /// two hosts that name each other never loop. It grants nothing.
    /// </summary>
    public const string ForwardedHeader = "X-Acta-Forwarded";

    private const string TraceParentHeader = "traceparent";
    private const string TraceStateHeader = "tracestate";

    private static readonly string VersionSegmentName = ActaEndpointRouteBuilderExtensions.ApiVersionSegment.TrimStart('/');

    private static readonly ConditionalWeakTable<ILedger, ConcurrentDictionary<string, CachedLedgerRoute>> RouteCache = new();
    private static readonly ConditionalWeakTable<RouteEndpoint, StrongBox<int>> VersionSegmentCache = new();

    // One connection pool for the process. No redirect is followed, so a credential goes only to the configured URL. No
    // cookie is kept between requests, a body is relayed as sent, and no trace header is added unless opted in, so only
    // the listed headers leave. A pooled connection is replaced in time to follow a DNS change.
    private static readonly HttpMessageInvoker Invoker = new(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
        }
    );

    private static readonly HttpMessageInvoker InvokerWithTrace = new(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ActivityHeadersPropagator = DistributedContextPropagator.Current,
        }
    );

    /// <summary>The filter for one mount.</summary>
    public static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> Filter(ActaEndpointOptions options) =>
        async (context, next) => await RouteAsync(context.HttpContext, options) ?? await next(context);

    // Null for this host's own ledger, else the answer.
    private static async ValueTask<object?> RouteAsync(HttpContext http, ActaEndpointOptions options)
    {
        var jobs = http.RequestServices.GetRequiredService<IJobs>();
        var ledger = jobs.Ledger;
        var sent = http.Request.Headers[LedgerHeader];
        if (sent.Count == 0)
        {
            // A named ledger and a hub answer only a request that names a ledger; the host's own capabilities are asked
            // with no name.
            var whose =
                ledger.Current?.LedgerName is { } own ? $"This host's ledger is '{own}'."
                : jobs.Provider is null ? "This host has no ledger of its own."
                : null;
            var operation = http.GetEndpoint()?.Metadata.GetMetadata<ActaOperationAttribute>()?.OperationId;
            return whose is not null && operation != GetCapabilitiesEndpoint.OperationId
                ? Refuse(
                    $"{whose} Send {LedgerHeader} with the name of the ledger the request is for.",
                    RouteTable.LedgerRequiredReasonCode
                )
                : null;
        }

        // Exactly one value, compared as written.
        if (sent is not [{ Length: > 0 } name])
        {
            return Refuse($"{LedgerHeader} names one ledger.", reasonCode: null);
        }

        // O(1) home-ledger fast path when the host's own name is loaded.
        var homeName = ledger.Current?.LedgerName;
        if (homeName is not null && string.Equals(homeName, name, StringComparison.Ordinal))
        {
            return null;
        }

        var forwarded = http.Request.Headers.ContainsKey(ForwardedHeader);
        if (forwarded && homeName is not null)
        {
            return Refuse(
                $"Another host sent this request on for ledger '{name}', and this host's ledger is not '{name}'. Check the URL "
                    + "that host has for the ledger.",
                RouteTable.LedgerMismatchReasonCode
            );
        }

        CachedLedgerRoute? peerRoute = null;
        if (!forwarded && RouteCache.TryGetValue(ledger, out var cachedRoutes) && cachedRoutes.TryGetValue(name, out var cached))
        {
            peerRoute = cached;
        }
        else
        {
            var found = (await ledger.ListAsync(new ListLedgersQuery(LedgerName: name), http.RequestAborted)).Items;
            if (found is [{ IsHome: true }])
            {
                return null;
            }

            if (forwarded)
            {
                return Refuse(
                    $"Another host sent this request on for ledger '{name}', and this host's ledger is not '{name}'. Check the URL "
                        + "that host has for the ledger.",
                    RouteTable.LedgerMismatchReasonCode
                );
            }

            if (found is not [{ ApiUrl: { } url }])
            {
                return Refuse(
                    $"This host's ledger is not '{name}', and it has no API URL for a ledger of that name.",
                    RouteTable.LedgerMismatchReasonCode
                );
            }

            peerRoute = new CachedLedgerRoute(url, new Uri(url).AbsolutePath.TrimEnd('/'));
            RouteCache.GetOrCreateValue(ledger)[name] = peerRoute;
        }

        return Target(http) is var (mount, below)
            ? await SendAsync(http, options, name, peerRoute, mount, below)
            : Refuse(
                "The path this host routed is not the request's path as written, so it is not sent on to another ledger.",
                reasonCode: null
            );
    }

    /// <summary>
    /// The request target as the client wrote it, cut at the version segment: the mount before it and the rest from it on,
    /// percent-escapes and query kept. Null unless the path as written decodes to the path the server routed, so what is
    /// sent on names the route this host matched and checked: a dot segment, which the server removes, and a path a
    /// middleware rewrote are refused. A <c>#</c> as written is refused too, since the request sent on would be cut there.
    /// </summary>
    internal static (string Mount, string Below)? Target(HttpContext http)
    {
        var request = http.Request;
        var raw = http.Features.Get<IHttpRequestFeature>()?.RawTarget ?? "";
        if (raw.Contains('#', StringComparison.Ordinal))
        {
            return null;
        }

        // The absolute form names a scheme and a host first, and the path starts at the slash after them.
        if (raw is not ['/', ..] && raw.IndexOf("://", StringComparison.Ordinal) is > 0 and var scheme)
        {
            raw = raw.IndexOf('/', scheme + 3) is >= 0 and var start ? raw[start..] : "/";
        }

        if (raw.Length == 0)
        {
            // A server that keeps no target as written, as the test server, gives the path it routed.
            raw = request.PathBase.ToUriComponent() + request.Path.ToUriComponent() + request.QueryString.ToUriComponent();
        }

        var query = raw.IndexOf('?', StringComparison.Ordinal);
        var path = query < 0 ? raw : raw[..query];
        var routedPath = request.PathBase.HasValue ? request.PathBase.Value + request.Path.Value : request.Path.Value;
        if (!string.Equals(Decode(path), routedPath, StringComparison.Ordinal))
        {
            return null;
        }

        // The version is the last literal of its text in the route's pattern, which holds every group the mount was mapped
        // in; the path base stands before the pattern, and the empty text before the leading slash before that.
        var endpoint = (RouteEndpoint)http.GetEndpoint()!;
        var versionIndex = VersionSegmentCache.GetValue(endpoint, static ep => new StrongBox<int>(FindVersionSegmentIndex(ep))).Value;
        if (versionIndex < 0)
        {
            return null;
        }
        var at = 1 + CountSlashes(request.PathBase.Value) + versionIndex;
        var cut = IndexOfNthSlash(path.AsSpan(), at);
        return cut >= 0 ? (path[..cut], raw[cut..]) : null;
    }

    private static int FindVersionSegmentIndex(RouteEndpoint endpoint)
    {
        var segments = endpoint.RoutePattern.PathSegments;
        for (var i = segments.Count - 1; i >= 0; i--)
        {
            if (segments[i].Parts is [RoutePatternLiteralPart literal] && literal.Content == VersionSegmentName)
            {
                return i;
            }
        }

        return -1;
    }

    private static int CountSlashes(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return 0;
        }

        var count = 0;
        foreach (var c in value)
        {
            if (c == '/')
            {
                count++;
            }
        }

        return count;
    }

    private static int IndexOfNthSlash(ReadOnlySpan<char> path, int nth)
    {
        var seen = 0;
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == '/' && ++seen == nth)
            {
                return i;
            }
        }

        return -1;
    }

    // A path as the server decodes it to route: every escape but that of a slash, which stays as written.
    private static string Decode(string path)
    {
        if (path.IndexOf('%', StringComparison.Ordinal) < 0)
        {
            return path;
        }

        var decoded = new StringBuilder(path.Length);
        for (var from = 0; ; )
        {
            var slash = path.IndexOf("%2F", from, StringComparison.OrdinalIgnoreCase);
            decoded.Append(Uri.UnescapeDataString(path[from..(slash < 0 ? path.Length : slash)]));
            if (slash < 0)
            {
                return decoded.ToString();
            }

            decoded.Append(path, slash, 3);
            from = slash + 3;
        }
    }

    private static async ValueTask<object?> SendAsync(
        HttpContext http,
        ActaEndpointOptions options,
        string name,
        CachedLedgerRoute peerRoute,
        string mount,
        string below
    )
    {
        var request = http.Request;
        var ct = http.RequestAborted;

        // The target is joined as text and sent as written: a canonical form would unescape what a route key escapes.
        using var message = new HttpRequestMessage(
            new HttpMethod(request.Method),
            new Uri(peerRoute.ApiUrl + below, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true })
        );

        // A server that does not say whether a body follows is taken to send one unless it declared none.
        var hasBody = http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? request.ContentLength != 0;
        if (hasBody || request.ContentType is not null)
        {
            // A body goes as a stream with the length it declared, chunked when it declared none. A content type with no
            // body goes with an empty one, so the ledger reads the same confirmation.
            message.Content = hasBody
                ? new BodyContent(request.Body, flushEachChunk: request.ContentLength is null)
                : new ByteArrayContent([]);
            message.Content.Headers.ContentLength = hasBody ? request.ContentLength : 0;
            if (request.ContentType is { } contentType)
            {
                message.Content.Headers.TryAddWithoutValidation(HeaderNames.ContentType, contentType);
            }
        }

        foreach (
            var header in (string[])
                [HeaderNames.Accept, HeaderNames.Authorization, LedgerHeader, options.Advanced.ControlConfirmationHeaderName]
        )
        {
            if (request.Headers.TryGetValue(header, out var values))
            {
                message.Headers.TryAddWithoutValidation(header, (IEnumerable<string?>)values);
            }
        }

        if (options.Advanced.PropagateLedgerTraceHeaders && (options.Advanced.LedgerHttpHandler is not null || Activity.Current is null))
        {
            foreach (var header in (string[])[TraceParentHeader, TraceStateHeader])
            {
                if (request.Headers.TryGetValue(header, out var values))
                {
                    message.Headers.TryAddWithoutValidation(header, (IEnumerable<string?>)values);
                }
            }
        }

        message.Headers.TryAddWithoutValidation(ForwardedHeader, "1");
        if (options.ConfigureLedgerRequest is { } configure)
        {
            // Whatever the host's hook throws is this ledger's failure, never the database's 503: only the caller's own
            // abort goes on to the error backstop.
            try
            {
                await configure(http, message);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                return Unreachable(http, name, $"The request for ledger '{name}' could not be prepared.", ex);
            }
        }

        HttpResponseMessage answer;
        using var customInvoker = options.Advanced.LedgerHttpHandler is { } handler
            ? new HttpMessageInvoker(handler, disposeHandler: false)
            : null;
        var invoker = customInvoker ?? (options.Advanced.PropagateLedgerTraceHeaders ? InvokerWithTrace : Invoker);
        using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            waiting.CancelAfter(options.Advanced.LedgerRequestTimeout);
            try
            {
                answer = await invoker.SendAsync(message, waiting.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
            {
                // The caller's own abort and the caller's own malformed body are not the ledger's failure, and the error
                // backstop answers each.
                ct.ThrowIfCancellationRequested();
                if (ex.InnerException is BadHttpRequestException malformed)
                {
                    ExceptionDispatchInfo.Throw(malformed);
                }

                return Unreachable(http, name, $"Ledger '{name}' did not answer.", ex);
            }
        }

        using (answer)
        {
            var status = (int)answer.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                return Unreachable(
                    http,
                    name,
                    $"Ledger '{name}' answered with a redirect ({status}), which is not followed.",
                    exception: null
                );
            }

            // Of the ledger's headers these cross, and no other: not its challenge, its cookies or its own relay mark.
            var response = http.Response;
            response.StatusCode = status;
            response.ContentType = answer.Content.Headers.ContentType?.ToString();
            response.ContentLength = answer.Content.Headers.ContentLength;
            // The body crosses as the ledger sent it, so a coding it carries is named to the caller as well.
            if (answer.Content.Headers.ContentEncoding.Count > 0)
            {
                response.Headers.ContentEncoding = answer.Content.Headers.ContentEncoding.ToArray();
            }

            if (answer.Headers.TryGetValues(RawPayload.FormatHeader, out var format))
            {
                response.Headers[RawPayload.FormatHeader] = format.ToArray();

                // Set, not copied: the browser gets the bytes from this host, as from RawPayload.Serve.
                response.Headers.XContentTypeOptions = "nosniff";
            }

            // A Location under the ledger's mount is the same route under this host's.
            var path = peerRoute.MountPath;
            if (answer.Headers.Location?.OriginalString is { } location && location.StartsWith(path + "/", StringComparison.Ordinal))
            {
                response.Headers.Location = mount + location[path.Length..];
            }

            response.Headers[LedgerHeader] = name;
            try
            {
                await using var body = await answer.Content.ReadAsStreamAsync(ct);
                await response.StartAsync(ct);
                await body.CopyToAsync(response.Body, ct);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
            {
                // The status has gone, so the caller learns of the ledger's failure as a cut connection and reads no short
                // body as whole. A caller who left gets the same and misses nothing, and its leaving is not the ledger's
                // failure, so it is not logged.
                if (!ct.IsCancellationRequested)
                {
                    LogFailure(http, name, "its answer broke off after the status was sent, so the caller's connection was cut", ex);
                }

                http.Abort();
            }

            return Results.Empty;
        }
    }

    /// <summary>
    /// The 502 for a ledger this host has no answer from to relay, logged with the cause the caller is not shown.
    /// </summary>
    private static IResult Unreachable(HttpContext http, string name, string detail, Exception? exception)
    {
        LogFailure(http, name, detail, exception);
        return Problem(StatusCodes.Status502BadGateway, "Ledger unreachable.", detail, RouteTable.LedgerUnreachableReasonCode);
    }

    private static void LogFailure(HttpContext http, string name, string detail, Exception? exception)
    {
        if (http.RequestServices.GetService<ILoggerFactory>() is { } logging)
        {
            ActaAspNetCoreLog.LedgerRequestFailed(logging.CreateLogger("Acta.AspNetCore"), exception, name, detail);
        }
    }

    private static IResult Refuse(string detail, string? reasonCode) =>
        Problem(StatusCodes.Status400BadRequest, "Invalid request.", detail, reasonCode);

    private static IResult Problem(int status, string title, string detail, string? reasonCode) =>
        Results.Problem(
            statusCode: status,
            title: title,
            detail: detail,
            extensions: reasonCode is null ? null : new Dictionary<string, object?> { ["reasonCode"] = reasonCode }
        );

    private sealed class CachedLedgerRoute
    {
        public readonly string ApiUrl;
        public readonly string MountPath;

        public CachedLedgerRoute(string ApiUrl, string MountPath)
        {
            this.ApiUrl = ApiUrl;
            this.MountPath = MountPath;
        }
    }

    // The caller's body, streamed on as it arrives; chunked bodies flush each read so incremental senders do not stall.
    private sealed class BodyContent(Stream body, bool flushEachChunk) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var size = flushEachChunk ? 16 * 1024 : 32 * 1024;
            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                int read;
                while ((read = await body.ReadAsync(buffer.AsMemory(0, size), cancellationToken)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    if (flushEachChunk)
                    {
                        await stream.FlushAsync(cancellationToken);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
