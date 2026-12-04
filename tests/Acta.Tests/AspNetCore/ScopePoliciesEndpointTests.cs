using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// AddActaScopePolicies defines the four policies from the scopes in a caller's token: <c>acta.read</c> holds on every
/// ledger and <c>acta.eu.read</c> on <c>eu</c> alone. The host here is <c>eu</c> with a line for <c>us</c> whose URL
/// drops every connection, so a request for <c>us</c> that passes the host's check answers 502 and a refused one 403.
/// </summary>
public sealed class ScopePoliciesEndpointTests : IDisposable
{
    private const string Claims = "X-Test-Claims";
    private const string Unauthenticated = "X-Test-Unauthenticated";
    private readonly DroppingListener _us = new();

    // Whether a request still carried the mark of the mount's own check once the mount had answered it.
    private readonly System.Collections.Concurrent.ConcurrentQueue<bool> _marked = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _us.Dispose();

    /// <summary>
    /// What a caller with these scopes may do on each ledger, whether the dashboard's pages open, which ledgers the list
    /// holds, and which permissions the host's capabilities answer, which are those on the host's own ledger. A request
    /// for us that passes the host's check is sent on and answers 502.
    /// </summary>
    [Theory]
    [InlineData(
        "acta.admin",
        "eu:read,enqueue,control,admin us:read,enqueue,control,admin page list:eu,us held:read,enqueue,control,admin"
    )]
    [InlineData("acta.read acta.us.control", "eu:read us:read,control page list:eu,us held:read")]
    [InlineData("acta.us.read", "eu: us:read page list:us held:")]
    [InlineData("acta.eu.enqueue", "eu:read,enqueue us: page list:eu held:read,enqueue")]
    [InlineData("acta.eu.admin", "eu:read,enqueue,control,admin us: page list:eu held:read,enqueue,control,admin")]
    [InlineData("acta.eu.control acta.zz.admin", "eu:read,control us: page list:eu held:read,control")]
    [InlineData("acta.control acta.enqueue", "eu:read,enqueue,control us:read,enqueue,control page list:eu,us held:read,enqueue,control")]
    [InlineData("", "eu: us: list:403 held:403")]
    public async Task A_scope_holds_its_permission_on_every_ledger_or_on_the_one_it_names(string scopes, string expected)
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        var claims = $"scope={scopes}";

        var seen = new StringBuilder();
        foreach (var ledger in new[] { "eu", "us" })
        {
            var held = new List<string>();
            foreach (
                var (permission, method, path) in new[]
                {
                    ("read", HttpMethod.Get, "api/v1/jobs"),
                    ("enqueue", HttpMethod.Post, "api/v1/jobs"),
                    ("control", HttpMethod.Post, $"api/v1/jobs/{JobRef.New()}/pause"),
                    ("admin", HttpMethod.Post, "api/v1/namespaces/billing/suspend"),
                }
            )
            {
                var status = (await SendAsync(client, method, path, ledger, claims)).Status;
                if (status != HttpStatusCode.Forbidden)
                {
                    Assert.True(
                        ledger == "us" ? status == HttpStatusCode.BadGateway : (int)status < 300,
                        $"{ledger} {permission}: {status}"
                    );
                    held.Add(permission);
                }
            }

            seen.Append($"{ledger}:{string.Join(',', held)} ");
        }

        var page = (await SendAsync(client, HttpMethod.Get, "", ledger: null, claims)).Status;
        if (page != HttpStatusCode.Forbidden)
        {
            Assert.Equal(HttpStatusCode.OK, page);
            seen.Append("page ");
        }

        var list = await SendAsync(client, HttpMethod.Get, "api/v1/ledgers", ledger: null, claims);
        var capabilities = await SendAsync(client, HttpMethod.Get, "api/v1/capabilities", ledger: null, claims);
        seen.Append("list:").Append(Names(list, "items", item => item["ledgerName"]!.GetValue<string>()));
        seen.Append(" held:").Append(Names(capabilities, "permissions", held => held.GetValue<string>()["acta.".Length..]));

        Assert.Equal(expected, seen.ToString());
        Assert.DoesNotContain(true, _marked);
    }

    /// <summary>
    /// A request that names a ledger asks about that ledger on a route about the host too, and one that names none asks
    /// about the host's own on every other route, where it is then refused for the name it lacks.
    /// </summary>
    [Fact]
    public async Task A_named_ledger_is_the_one_asked_about_and_the_hosts_own_where_none_is_named()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        async Task<(HttpStatusCode Status, JsonNode? Body)> AsUsReaderAsync(string path, string? ledger) =>
            await SendAsync(client, HttpMethod.Get, path, ledger, "scope=acta.us.read");

        Assert.Equal("us", Names(await AsUsReaderAsync("api/v1/ledgers", "us"), "items", item => item["ledgerName"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.Forbidden, (await AsUsReaderAsync("api/v1/ledgers", "zz")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await AsUsReaderAsync("api/v1/capabilities", "eu")).Status);
        Assert.Equal(HttpStatusCode.BadGateway, (await AsUsReaderAsync("api/v1/capabilities", "us")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await AsUsReaderAsync("api/v1/jobs", ledger: null)).Status);

        var own = await SendAsync(client, HttpMethod.Get, "api/v1/jobs", ledger: null, "scope=acta.eu.read");

        Assert.Equal(HttpStatusCode.BadRequest, own.Status);
        Assert.Equal("ledger-required", own.Body!["reasonCode"]!.GetValue<string>());
    }

    /// <summary>A scope counts on an identity something authenticated, and beside one it still counts for nothing on one nothing did.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_scope_counts_on_an_authenticated_identity_alone(bool onAuthenticated)
    {
        var (app, _) = await StartAsync();
        await using var _2 = app;
        Claim[] scope = [new("scope", "acta.admin")];
        var user = new ClaimsPrincipal([
            new ClaimsIdentity(onAuthenticated ? scope : [], "Test"),
            new ClaimsIdentity(onAuthenticated ? [] : scope),
        ]);

        var result = await app
            .Services.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(user, resource: null, ActaPermissions.Read);

        Assert.Equal(onAuthenticated, result.Succeeded);
    }

    /// <summary>A scope is read where an identity provider puts it: scope, scp and roles, as the token names them and as the JWT handler maps them.</summary>
    [Theory]
    [InlineData("scope", true)]
    [InlineData("scp", true)]
    [InlineData("http://schemas.microsoft.com/identity/claims/scope", true)]
    [InlineData("roles", true)]
    [InlineData(ClaimTypes.Role, true)]
    [InlineData("permissions", false)]
    public async Task A_scope_is_read_from_the_scope_and_role_claims(string claimType, bool held)
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var read = await SendAsync(client, HttpMethod.Get, "api/v1/jobs", "eu", $"{claimType}=openid acta.eu.read");

        Assert.Equal(held ? HttpStatusCode.OK : HttpStatusCode.Forbidden, read.Status);
    }

    /// <summary>What is not <c>acta.read</c> or <c>acta.eu.read</c> in form, spelling and case counts for nothing, on a page too.</summary>
    [Theory]
    [InlineData("acta.eu.read.all")]
    [InlineData("acta..read")]
    [InlineData("acta.eu.delete")]
    [InlineData("acta.delete")]
    [InlineData("jobs.read")]
    [InlineData("ACTA.READ")]
    [InlineData("acta.eu.Read")]
    public async Task A_scope_that_is_not_one_of_actas_counts_for_nothing(string scope)
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var read = await SendAsync(client, HttpMethod.Get, "api/v1/jobs", "eu", $"scope={scope}");
        var page = await SendAsync(client, HttpMethod.Get, "", ledger: null, $"scope={scope}");

        Assert.Equal(HttpStatusCode.Forbidden, read.Status);
        Assert.Equal(HttpStatusCode.Forbidden, page.Status);
    }

    /// <summary>A ledger's name is compared as written, so a scope that spells it in another case names another ledger: it opens the pages and holds nothing on eu.</summary>
    [Fact]
    public async Task A_scope_names_its_ledger_as_written()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var read = await SendAsync(client, HttpMethod.Get, "api/v1/jobs", "eu", "scope=acta.EU.read");
        var list = await SendAsync(client, HttpMethod.Get, "api/v1/ledgers", ledger: null, "scope=acta.EU.read");

        Assert.Equal(HttpStatusCode.Forbidden, read.Status);
        Assert.Equal("", Names(list, "items", item => item["ledgerName"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_scope_on_an_identity_nothing_authenticated_counts_for_nothing()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        var read = await SendAsync(client, HttpMethod.Get, "api/v1/jobs", "eu", "scope=acta.admin", authenticated: false);

        Assert.Equal(HttpStatusCode.Unauthorized, read.Status);
    }

    /// <summary>
    /// A header that names no one ledger asks about none: a scope for one ledger does not pass, and a scope for every
    /// ledger passes on to the refusal of the header itself.
    /// </summary>
    [Fact]
    public async Task A_header_that_names_no_one_ledger_is_held_by_a_scope_for_every_ledger_alone()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;

        async Task<HttpStatusCode> TwiceAsync(string scope)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/acta/api/v1/jobs");
            request.Headers.Add("X-Acta-Ledger", ["eu", "eu"]);
            request.Headers.Add(Claims, $"scope={scope}");
            using var response = await client.SendAsync(request, Ct);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Forbidden, await TwiceAsync("acta.eu.read"));
        Assert.Equal(HttpStatusCode.BadRequest, await TwiceAsync("acta.read"));
    }

    /// <summary>
    /// A hub has no ledger of its own: a scope for any ledger opens its pages, its list and its capabilities, which hold
    /// what the caller has on every ledger, and a request that names no ledger asks about none.
    /// </summary>
    [Fact]
    public async Task A_hub_opens_to_a_scope_for_any_ledger_and_holds_none_itself()
    {
        var (app, client) = await StartAsync(hub: true);
        await using var _ = app;
        async Task<(HttpStatusCode Status, JsonNode? Body)> GetAsync(string path, string? ledger, string scope) =>
            await SendAsync(client, HttpMethod.Get, path, ledger, $"scope={scope}");

        var capabilities = await GetAsync("api/v1/capabilities", ledger: null, "acta.us.read");

        Assert.Equal(HttpStatusCode.OK, (await GetAsync("", ledger: null, "acta.us.read")).Status);
        Assert.Equal(
            "us",
            Names(await GetAsync("api/v1/ledgers", ledger: null, "acta.us.read"), "items", item => item["ledgerName"]!.GetValue<string>())
        );
        Assert.Equal("", Names(capabilities, "permissions", held => held.GetValue<string>()));
        Assert.Equal(
            "acta.read,acta.control",
            Names(await GetAsync("api/v1/capabilities", ledger: null, "acta.control"), "permissions", held => held.GetValue<string>())
        );
        Assert.Null(capabilities.Body!["provider"]);
        Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync("api/v1/jobs", "us", "acta.us.read")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("api/v1/jobs", ledger: null, "acta.us.read")).Status);
        Assert.Equal("ledger-required", (await GetAsync("api/v1/jobs", ledger: null, "acta.read")).Body!["reasonCode"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync("", ledger: null, "jobs.read")).Status);
    }

    /// <summary>A ledger with no name is held by a scope for every ledger alone, and its pages open to no other.</summary>
    [Fact]
    public async Task A_ledger_with_no_name_is_held_by_a_scope_for_every_ledger_alone()
    {
        var (app, client) = await StartAsync(named: false);
        await using var _ = app;

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "api/v1/jobs", ledger: null, "scope=acta.read")).Status);
        foreach (var path in new[] { "api/v1/jobs", "api/v1/ledgers", "api/v1/capabilities", "" })
        {
            Assert.Equal(
                HttpStatusCode.Forbidden,
                (await SendAsync(client, HttpMethod.Get, path, ledger: null, "scope=acta.eu.read")).Status
            );
        }
    }

    /// <summary>
    /// A policy asked outside the mount's own check. With no request there is no ledger to ask about, and only a scope for
    /// every ledger holds it. On a route of the host's own, with no header, it is about the host's ledger: a scope for
    /// another ledger, which would open the dashboard's pages, does not hold it.
    /// </summary>
    [Theory]
    [InlineData("acta.read", false, true)]
    [InlineData("acta.eu.read", false, false)]
    [InlineData("acta.eu.read", true, true)]
    [InlineData("acta.us.read", true, false)]
    public async Task Outside_the_mounts_check_a_policy_is_about_the_hosts_ledger_or_none(string scope, bool inRequest, bool held)
    {
        var (app, _) = await StartAsync();
        await using var _2 = app;
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope", scope)], "Test"));
        var http = inRequest ? new DefaultHttpContext { RequestServices = app.Services } : null;

        var result = await app.Services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(user, http, ActaPermissions.Read);

        Assert.Equal(held, result.Succeeded);
    }

    // The host eu, one whose ledger has no name, or a hub: permissions required, controls on, and the caller's claims taken
    // from a test header as type=value pairs.
    private Task<(WebApplication App, HttpClient Client)> StartAsync(bool named = true, bool hub = false)
    {
        var fakes = new FakeOperations();
        if (hub)
        {
            fakes.Provider = null;
            fakes.Ledger.Hub = true;
            fakes.Ledger.Lines["us"] = _us.Url;
        }
        else if (named)
        {
            fakes.Ledger.Current = new GetLedgerResponse("eu", null, null);
            fakes.Ledger.Lines["us"] = _us.Url;
        }

        return TestDashboardHost.StartAsync(
            options =>
            {
                options.RequirePermissions = true;
                options.EnableControls = true;
            },
            builder => builder.Services.AddAuthorization(options => options.AddActaScopePolicies()),
            fakes,
            app =>
                app.Use(
                    async (http, next) =>
                    {
                        if (http.Request.Headers[Claims] is [{ } claims])
                        {
                            var identity = new ClaimsIdentity(
                                claims.Split(';').Select(claim => claim.Split('=', 2)).Select(pair => new Claim(pair[0], pair[1])),
                                http.Request.Headers.ContainsKey(Unauthenticated) ? null : "Test"
                            );
                            http.User = new ClaimsPrincipal(identity);
                        }

                        await next(http);
                        _marked.Enqueue(http.Items.ContainsKey(PermissionFilter.CallerKey));
                    }
                )
        );
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string? ledger,
        string claims,
        bool authenticated = true
    )
    {
        using var request = new HttpRequestMessage(method, "/acta/" + path);
        if (method != HttpMethod.Get)
        {
            // An enqueue names its job, and a control takes an empty object.
            var body = path.EndsWith("/jobs", StringComparison.Ordinal) ? """{"jobNamespace":"billing","jobName":"send-invoice"}""" : "{}";
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        request.Headers.Add(Claims, claims);
        if (ledger is not null)
        {
            request.Headers.Add("X-Acta-Ledger", ledger);
        }

        if (!authenticated)
        {
            request.Headers.Add(Unauthenticated, "1");
        }

        using var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        var json = response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.Ordinal) == true;
        return (response.StatusCode, json && text.Length > 0 ? JsonNode.Parse(text) : null);
    }

    // The names in an answer's array, or the status of an answer that is not a 200.
    private static string Names((HttpStatusCode Status, JsonNode? Body) answer, string member, Func<JsonNode, string> name) =>
        answer.Status == HttpStatusCode.OK
            ? string.Join(',', answer.Body![member]!.AsArray().Select(item => name(item!)))
            : ((int)answer.Status).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
