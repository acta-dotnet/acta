using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// Which ledger a request is for is read from its X-Acta-Ledger header: a named ledger answers a request that names it,
/// a ledger with no name takes none, and GET /ledgers and the host's capabilities are about the host and take none
/// anywhere. Nothing here is sent on; <see cref="LedgerForwardingTests"/> covers that.
/// </summary>
public sealed class LedgerHeaderEndpointTests
{
    private const string Holds = "X-Test-Holds";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_ledger_with_no_name_takes_no_header_and_refuses_one()
    {
        var (app, client) = await TestDashboardHost.StartAsync();
        await using var _ = app;

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "jobs")).Status);
        AssertRefused(await SendAsync(client, "jobs", "eu"), RouteTable.LedgerMismatchReasonCode);
    }

    [Fact]
    public async Task A_named_ledger_answers_a_request_that_names_it_and_refuses_one_that_names_none()
    {
        var (app, client) = await StartNamedAsync(options => options.EnableControls = true);
        await using var _ = app;

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, "jobs", "eu")).Status);
        var read = await SendAsync(client, "jobs");
        var control = await SendAsync(client, $"jobs/{JobRef.New()}/pause", ledger: null, HttpMethod.Post);

        AssertRefused(read, RouteTable.LedgerRequiredReasonCode);
        AssertRefused(control, RouteTable.LedgerRequiredReasonCode);
        Assert.Contains("'eu'", read.Body!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    /// <summary>The name is compared as written, and a line the host reaches by its database is no ledger of this API.</summary>
    [Theory]
    [InlineData("zz")]
    [InlineData("EU")]
    [InlineData("eu, us")]
    [InlineData("db")]
    public async Task A_name_the_host_does_not_answer_for_is_a_mismatch(string name)
    {
        var (app, client) = await StartNamedAsync();
        await using var _ = app;

        AssertRefused(await SendAsync(client, "jobs", name), RouteTable.LedgerMismatchReasonCode);
    }

    /// <summary>
    /// The marker of a request another host sent on only restricts: this host answers it for its own ledger and never
    /// sends it on, though it has a URL for the ledger named. Sent on, the answer would be the 502 of that dead URL.
    /// </summary>
    [Fact]
    public async Task A_request_another_host_sent_on_is_answered_here_or_refused()
    {
        var (app, client) = await StartNamedAsync();
        await using var _ = app;

        var own = await SendAsync(client, "jobs", "eu", forwarded: true);
        var other = await SendAsync(client, "jobs", "us", forwarded: true);

        Assert.Equal(HttpStatusCode.OK, own.Status);
        AssertRefused(other, RouteTable.LedgerMismatchReasonCode);
    }

    [Fact]
    public async Task Capabilities_with_no_header_answers_for_the_host()
    {
        var (app, client) = await StartNamedAsync();
        await using var _ = app;

        var bare = await SendAsync(client, "capabilities");
        var named = await SendAsync(client, "capabilities", "eu");

        Assert.Equal(HttpStatusCode.OK, bare.Status);
        Assert.Equal("eu", bare.Body!["ledger"]!["ledgerName"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(bare.Body, named.Body));
        AssertRefused(await SendAsync(client, "capabilities", "zz"), RouteTable.LedgerMismatchReasonCode);
    }

    /// <summary>
    /// The list is the host's own ledger, then each ledger a line gave an API URL, by name. It answers whatever the header
    /// says, and a line's URL stays off the wire.
    /// </summary>
    [Fact]
    public async Task The_list_is_the_hosts_ledger_then_the_ledgers_it_reaches_by_their_api()
    {
        var (app, client) = await StartNamedAsync();
        await using var _ = app;

        var bare = await SendAsync(client, "ledgers");
        var named = await SendAsync(client, "ledgers", "zz");

        Assert.Equal(HttpStatusCode.OK, bare.Status);
        Assert.Equal(
            """[{"ledgerName":"eu","isHome":true},{"ledgerName":"ap","isHome":false},{"ledgerName":"us","isHome":false}]""",
            bare.Body!["items"]!.ToJsonString()
        );
        Assert.True(JsonNode.DeepEquals(bare.Body, named.Body));
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(client, "ledgers?ledgerName=eu")).Status);
    }

    [Fact]
    public async Task A_host_with_one_unnamed_ledger_lists_one_item_with_no_name()
    {
        var (app, client) = await TestDashboardHost.StartAsync();
        await using var _ = app;

        var list = await SendAsync(client, "ledgers");

        Assert.Equal("""[{"ledgerName":null,"isHome":true}]""", list.Body!["items"]!.ToJsonString());
    }

    /// <summary>
    /// Under RequirePermissions the list holds the ledgers the caller may read, each asked of the read policy as a request
    /// that names it would ask, and the host's capabilities hold what the caller has on the host's own ledger. The
    /// caller's own header is back in place after.
    /// </summary>
    [Theory]
    [InlineData("eu:acta.read,us:acta.read,us:acta.control", new[] { "eu", "us" }, new[] { "acta.read" })]
    [InlineData("us:acta.read", new[] { "us" }, new string[0])]
    [InlineData("eu:acta.read,eu:acta.admin", new[] { "eu" }, new[] { "acta.read", "acta.admin" })]
    public async Task The_list_holds_the_ledgers_the_caller_may_read(string holds, string[] listed, string[] permissions)
    {
        var after = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (app, client) = await StartNamedAsync(
            options => options.RequirePermissions = true,
            builder =>
                builder.Services.AddAuthorization(options =>
                {
                    foreach (var permission in PermissionFilter.Permissions)
                    {
                        // What a policy over ledgers does: the ledger asked about is the header's, and with no header a
                        // caller who holds anything is let in to the routes about the host.
                        options.AddPolicy(permission, rule =>
                            rule.RequireAssertion(context =>
                                context.Resource is HttpContext http
                                && http.Request.Headers[Holds].ToString().Split(',') is var held
                                && (
                                    http.Request.Headers["X-Acta-Ledger"].ToString() is { Length: > 0 } ledger
                                        ? held.Contains($"{ledger}:{permission}")
                                        : permission == ActaPermissions.Read
                                )
                            )
                        );
                    }
                }),
            app =>
                app.Use(
                    async (http, next) =>
                    {
                        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator")], "Test"));
                        await next(http);
                        after.Enqueue(http.Request.Headers["X-Acta-Ledger"].ToString());
                    }
                )
        );
        await using var _ = app;

        var list = await SendAsync(client, "ledgers", ledger: null, holds: holds);
        var capabilities = await SendAsync(client, "capabilities", ledger: null, holds: holds);

        Assert.Equal(listed, list.Body!["items"]!.AsArray().Select(item => item!["ledgerName"]!.GetValue<string>()));
        Assert.Equal(permissions, capabilities.Body!["permissions"]!.AsArray().Select(held => held!.GetValue<string>()));
        Assert.Equal(2, after.Count);
        Assert.All(after, header => Assert.Equal("", header));
    }

    [Fact]
    public async Task Permission_probes_expose_per_ledger_context_via_IHttpContextAccessor_without_clearing_live_accessor()
    {
        var accessorIntactAfter = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        var liveHeaderAfter = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var (app, client) = await StartNamedAsync(
            options => options.RequirePermissions = true,
            builder =>
            {
                builder.Services.AddHttpContextAccessor();
                builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, AccessorLedgerHandler>();
                builder.Services.AddAuthorization(options =>
                {
                    foreach (var permission in PermissionFilter.Permissions)
                    {
                        options.AddPolicy(permission, rule => rule.AddRequirements(new AccessorPermissionRequirement(permission)));
                    }
                });
            },
            app =>
                app.Use(
                    async (http, next) =>
                    {
                        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator")], "Test"));
                        await next(http);
                        var accessor = http.RequestServices.GetRequiredService<IHttpContextAccessor>();
                        accessorIntactAfter.Enqueue(ReferenceEquals(accessor.HttpContext, http));
                        liveHeaderAfter.Enqueue(http.Request.Headers["X-Acta-Ledger"].ToString());
                    }
                )
        );
        await using var _ = app;

        const string holds = "eu:acta.read,ap:acta.read";
        var list = await SendAsync(client, "ledgers", ledger: null, holds: holds);
        var capabilities = await SendAsync(client, "capabilities", ledger: null, holds: holds);

        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal(["eu", "ap"], list.Body!["items"]!.AsArray().Select(item => item!["ledgerName"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.OK, capabilities.Status);
        Assert.Equal([ActaPermissions.Read], capabilities.Body!["permissions"]!.AsArray().Select(held => held!.GetValue<string>()));
        Assert.Equal([true, true], accessorIntactAfter);
        Assert.Equal(["", ""], liveHeaderAfter);
    }

    private sealed record AccessorPermissionRequirement(string Permission) : Microsoft.AspNetCore.Authorization.IAuthorizationRequirement;

    private sealed class AccessorLedgerHandler(IHttpContextAccessor accessor)
        : Microsoft.AspNetCore.Authorization.AuthorizationHandler<AccessorPermissionRequirement>
    {
        protected override Task HandleRequirementAsync(
            Microsoft.AspNetCore.Authorization.AuthorizationHandlerContext context,
            AccessorPermissionRequirement requirement
        )
        {
            var http = accessor.HttpContext;
            if (http is null)
            {
                return Task.CompletedTask;
            }

            var held = http.Request.Headers[Holds].ToString().Split(',');
            var allowed = http.Request.Headers["X-Acta-Ledger"].ToString() is { Length: > 0 } ledger
                ? held.Contains($"{ledger}:{requirement.Permission}")
                : requirement.Permission == ActaPermissions.Read;
            if (allowed)
            {
                context.Succeed(requirement);
            }
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Custom_LedgerHttpHandler_and_PropagateLedgerTraceHeaders_forward_trace_context()
    {
        string? seenTraceParent = null;
        string? seenLedger = null;
        using var handler = new StubHttpMessageHandler(req =>
        {
            seenTraceParent = req.Headers.TryGetValues("traceparent", out var tp) ? tp.SingleOrDefault() : null;
            seenLedger = req.Headers.TryGetValues("X-Acta-Ledger", out var l) ? l.SingleOrDefault() : null;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"items":[],"nextCursor":null,"hasMore":false,"pageSize":50,"totalCount":null}""",
                    Encoding.UTF8,
                    "application/json"
                ),
            };
        });
        var (app, client) = await StartNamedAsync(options =>
        {
            options.Advanced.LedgerHttpHandler = handler;
            options.Advanced.PropagateLedgerTraceHeaders = true;
            options.Advanced.LedgerRequestTimeout = TimeSpan.FromSeconds(30);
        });
        await using var _ = app;

        const string trace = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01";
        using var request = new HttpRequestMessage(HttpMethod.Get, "/acta/api/v1/jobs");
        request.Headers.Add("X-Acta-Ledger", "us");
        request.Headers.Add("traceparent", trace);
        using var response = await client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("us", seenLedger);
        Assert.Equal(trace, seenTraceParent);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(send(request));
    }

    // A host whose ledger is eu, with a line by URL for ap and us, at an address nothing listens on, and one by database for db.
    private static Task<(WebApplication App, HttpClient Client)> StartNamedAsync(
        Action<ActaDashboardOptions>? configure = null,
        Action<WebApplicationBuilder>? configureBuilder = null,
        Action<WebApplication>? configureApp = null
    )
    {
        var fakes = new FakeOperations();
        fakes.Ledger.Current = new GetLedgerResponse("eu", null, null);
        fakes.Ledger.Lines["us"] = "http://127.0.0.1:1/acta/api";
        fakes.Ledger.Lines["ap"] = "http://127.0.0.1:1/acta/api";
        fakes.Ledger.Lines["db"] = null;
        return TestDashboardHost.StartAsync(configure, configureBuilder, fakes, configureApp);
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(
        HttpClient client,
        string below,
        string? ledger = null,
        HttpMethod? method = null,
        bool forwarded = false,
        string? holds = null
    )
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, "/acta/api/v1/" + below);
        if (request.Method != HttpMethod.Get)
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        foreach (var (name, value) in new[] { ("X-Acta-Ledger", ledger), ("X-Acta-Forwarded", forwarded ? "1" : null), (Holds, holds) })
        {
            if (value is not null)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private static void AssertRefused((HttpStatusCode Status, JsonNode? Body) answer, string reasonCode)
    {
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.Equal(reasonCode, answer.Body?["reasonCode"]?.GetValue<string>());
    }
}
