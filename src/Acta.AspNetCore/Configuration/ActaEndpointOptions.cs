using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Acta.AspNetCore;

/// <summary>
/// Host-facing options for the HTTP API endpoints (queries and job controls). The package maps
/// endpoints only; the host owns authentication and authorization through
/// <see cref="ConfigureEndpoints"/>.
/// </summary>
public class ActaEndpointOptions
{
    private readonly ActaEndpointAdvancedOptions _advanced;

    public ActaEndpointOptions()
        : this(new ActaEndpointAdvancedOptions()) { }

    internal ActaEndpointOptions(ActaEndpointAdvancedOptions advanced)
    {
        _advanced = advanced;
    }

    /// <summary>
    /// Whether every endpoint rejects with 403 a request from another machine, and a local one, a Unix socket's with no
    /// remote address included, that names the host by anything but <c>localhost</c> or an IP address (a DNS-rebinding
    /// page, or a proxy forwarding a public name). On by default. Set to false, the guard is lifted everywhere under
    /// <see cref="RequirePermissions"/> or <see cref="ActaEndpointAdvancedOptions.UnsafeAllowAnonymousRemoteAccess"/>;
    /// otherwise only from an endpoint that requires the host's authorization (<c>RequireAuthorization</c>) with no
    /// <c>AllowAnonymous</c> over it. A fallback policy does not lift it: the framework refuses to serve an endpoint that
    /// requires authorization without the authorization middleware, and makes no such check for a fallback policy.
    /// </summary>
    public bool LocalOnly { get; set; } = true;

    /// <summary>
    /// Whether the mutating routes act: the job controls, enqueue, the input update, signals, and the schedule,
    /// definition, tenant, namespace, alert, outbox, calendar, and tag controls. Off by default: controls mutate jobs, so
    /// the host opts in alongside its authorization. While it is off, each of those routes answers 403 with a problem
    /// that names this option, after the loopback guard and the permission check.
    /// </summary>
    public bool EnableControls { get; set; }

    /// <summary>
    /// Whether Acta authorizes every request against the host's policy named for the operation's permission, one of
    /// <see cref="ActaPermissions"/>; the dashboard's pages need <see cref="ActaPermissions.Read"/>. Off by default. The
    /// host defines the four policies with <c>AddAuthorization</c>, and mapping throws when one is missing. A call with no
    /// credential is challenged by the host's scheme: an API call answers 401 with the scheme's <c>WWW-Authenticate</c>
    /// challenge and never a redirect, and a page answers as the scheme does, such as a redirect to sign in. A request
    /// whose policy refuses it answers a 403 that names the permission.
    /// </summary>
    public bool RequirePermissions { get; set; }

    /// <summary>
    /// Hook over the mapped route group; the place to call <c>RequireAuthorization</c>. On <c>MapActa</c> of Acta.Dashboard the group
    /// covers HTML, assets, queries, and controls together. With <see cref="LocalOnly"/> = false a hook lets mapping
    /// proceed, but an endpoint answers a remote request only when it requires authorization, from the hook or a parent
    /// group, with no <c>AllowAnonymous</c> over it; a fallback policy does not count. Authorization added here runs in
    /// the host's middleware before <see cref="RequirePermissions"/> checks a route, and answers a call with no
    /// credential as the host's scheme does, which for a cookie scheme is a redirect to its login page.
    /// </summary>
    public Action<RouteGroupBuilder>? ConfigureEndpoints { get; set; }

    /// <summary>
    /// Called on each request this host sends on to another ledger's API, one an <c>AddLedger</c> line gave a URL with
    /// <c>UseApi</c>, when its URL, its <c>X-Acta-Ledger</c> header and the caller's <c>Authorization</c> header are set
    /// and before it is sent. Unset, the caller's <c>Authorization</c> header goes on as it came, and none when the
    /// caller sent none. Set it where that header is not what the other ledger takes, as behind a cookie sign-in:
    /// <c>request.Headers.Authorization = new("Bearer", token)</c>.
    /// </summary>
    public Func<HttpContext, HttpRequestMessage, Task>? ConfigureLedgerRequest { get; set; }

    /// <summary>Advanced endpoint security, CSRF confirmation, and peer-ledger forwarding settings.</summary>
    public virtual ActaEndpointAdvancedOptions Advanced => _advanced;

    /// <summary>Longest accepted control reason message; fixed at 512 matching events.message.</summary>
    internal int MaxReasonMessageLength { get; set; } = 512;
}

/// <summary>
/// Advanced security, CSRF confirmation, and peer-ledger forwarding settings on <see cref="ActaEndpointOptions"/>.
/// </summary>
public class ActaEndpointAdvancedOptions
{
    /// <summary>
    /// Acknowledges intentionally serving remote clients with no authorization at all: with
    /// <see cref="ActaEndpointOptions.LocalOnly"/> = false it lifts the loopback guard from every endpoint, whatever
    /// authorization the endpoint carries. Mapping with <see cref="ActaEndpointOptions.LocalOnly"/> = false throws unless
    /// the host sets this, sets <see cref="ActaEndpointOptions.RequirePermissions"/>, or supplies
    /// <see cref="ActaEndpointOptions.ConfigureEndpoints"/>; the name is meant to read as dangerously as the exposure is.
    /// </summary>
    public bool UnsafeAllowAnonymousRemoteAccess { get; set; }

    /// <summary>
    /// Whether a control request must show that it is no cross-site form post, by one of three headers a page on another
    /// origin cannot send without a CORS preflight: the confirmation header with the value <c>true</c>, a JSON content
    /// type, or a <c>Bearer</c> authorization header. It is the API's barrier against cross-site request forgery, not
    /// authentication. Turn it off only where the host supplies antiforgery of its own and no ambient credentials
    /// (integrated Windows auth, <c>SameSite=None</c> cookies) reach the API.
    /// </summary>
    public bool RequireControlConfirmation { get; set; } = true;

    /// <summary>
    /// Name of the control confirmation header. Mapping throws when it is empty or one of the CORS-safelisted request
    /// headers <c>Accept</c>, <c>Accept-Language</c>, <c>Content-Language</c>, <c>Content-Type</c>, and <c>Range</c>,
    /// which a page on any origin may send without a preflight.
    /// </summary>
    public string ControlConfirmationHeaderName { get; set; } = "X-Acta-Control";

    /// <summary>
    /// How long a forwarded ledger request waits for the peer ledger to begin answering before timing out as 502.
    /// Defaults to 100 seconds. Must be greater than <see cref="TimeSpan.Zero"/> and at most
    /// <c>TimeSpan.FromMilliseconds(int.MaxValue)</c>.
    /// </summary>
    public TimeSpan LedgerRequestTimeout { get; set; } = TimeSpan.FromSeconds(100);

    /// <summary>
    /// Optional <see cref="HttpMessageHandler"/> for requests forwarded to peer ledgers (for example to configure mTLS,
    /// a proxy, or a test transport). When null, Acta uses its own pooled handler. The caller owns the handler's lifetime.
    /// Any <see cref="SocketsHttpHandler"/> or <see cref="HttpClientHandler"/> in the handler chain must set
    /// <c>AllowAutoRedirect = false</c> and <c>UseCookies = false</c>.
    /// </summary>
    public HttpMessageHandler? LedgerHttpHandler { get; set; }

    /// <summary>
    /// Whether forwarded requests to peer ledgers propagate W3C trace context headers (<c>traceparent</c> and
    /// <c>tracestate</c>). Off by default so only the explicit allowlist of headers crosses between hosts.
    /// </summary>
    public bool PropagateLedgerTraceHeaders { get; set; }
}
