using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// A host sends a request on to the ledger its X-Acta-Ledger header names, when a line gave that ledger an API URL, after
/// every check it makes for its own ledger, and answers with that ledger's answer. Every host here is Kestrel on a
/// loopback port, each Acta host on its own SQLite file, and the ledger <c>us</c> starts first. The facts run one after
/// another, so each counts the requests that reached <c>us</c> while it ran.
/// </summary>
public sealed class LedgerForwardingTests(LedgerForwardingTests.Hosts hosts) : IClassFixture<LedgerForwardingTests.Hosts>
{
    private const string Namespace = "ledger-forward";
    private const string Ledger = "X-Acta-Ledger";
    private const string Confirm = "X-Acta-Control";
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// This host's mount is mapped inside a route group whose own prefix holds a segment spelled like the version, and the
    /// read still reaches us under us's mount.
    /// </summary>
    [Fact]
    public async Task A_control_on_a_host_with_controls_off_is_refused_there_and_a_read_is_sent_on()
    {
        var job = await EnqueueOnUsAsync();
        var before = hosts.Us.Seen.Count;

        using var refused = await SendAsync(hosts.HomeOff, HttpMethod.Post, $"jobs/{job}/cancel", "{}", (Ledger, "us"), (Confirm, "true"));

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("Controls disabled.", (await ProblemAsync(refused))["title"]!.GetValue<string>());
        Assert.Equal(before, hosts.Us.Seen.Count);

        using var read = await SendAsync(hosts.HomeOff, HttpMethod.Get, $"jobs/{job}", null, (Ledger, "us"));

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal($"/acta/api/v1/jobs/{job}", Assert.Single(hosts.Us.Seen.Skip(before)).RawTarget);
    }

    /// <summary>
    /// A control with no confirmation header, a credential that is no bearer token and a body that is not JSON is refused
    /// by Home. Confirmed, the same request reaches us, which answers its own 415 for the text body.
    /// </summary>
    [Fact]
    public async Task An_unconfirmed_control_is_refused_there_and_a_confirmed_one_is_sent_on()
    {
        var job = await EnqueueOnUsAsync();
        var before = hosts.Us.Seen.Count;

        using var refused = await SendContentAsync(
            hosts.Home,
            HttpMethod.Post,
            $"jobs/{job}/cancel",
            new StringContent("reason=x", Encoding.UTF8, "text/plain"),
            (Ledger, "us"),
            ("Authorization", "Basic dXNlcjpwYXNz")
        );

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("Control request not confirmed.", (await ProblemAsync(refused))["title"]!.GetValue<string>());
        Assert.Equal(before, hosts.Us.Seen.Count);

        using var confirmed = await SendContentAsync(
            hosts.Home,
            HttpMethod.Post,
            $"jobs/{job}/cancel",
            new StringContent("reason=x", Encoding.UTF8, "text/plain"),
            (Ledger, "us"),
            (Confirm, "true")
        );

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, confirmed.StatusCode);
        Assert.Equal(before + 1, hosts.Us.Seen.Count);
    }

    /// <summary>Home asks its policy about the ledger the request names: holding a permission on another ledger sends nothing on.</summary>
    [Theory]
    [InlineData("GET", null)]
    [InlineData("GET", "home:acta.read")]
    [InlineData("POST", "us:acta.read")]
    [InlineData("POST", "home:acta.control")]
    public async Task A_caller_the_permission_check_refuses_is_refused_there(string method, string? holds)
    {
        var job = await EnqueueOnUsAsync();
        var before = hosts.Us.Seen.Count;
        var path = method == "GET" ? $"jobs/{job}" : $"jobs/{job}/cancel";
        (string, string)[] headers = holds is null ? [(Ledger, "us")] : [(Ledger, "us"), (Hosts.HoldsHeader, holds)];

        using var refused = await SendAsync(hosts.HomePerm, new HttpMethod(method), path, method == "GET" ? null : "{}", headers);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    [Fact]
    public async Task A_caller_who_holds_the_permission_on_the_named_ledger_is_sent_on()
    {
        var job = await EnqueueOnUsAsync();
        var before = hosts.Us.Seen.Count;

        using var read = await SendAsync(
            hosts.HomePerm,
            HttpMethod.Get,
            $"jobs/{job}",
            null,
            (Ledger, "us"),
            (Hosts.HoldsHeader, "us:acta.read")
        );

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(before + 1, hosts.Us.Seen.Count);
    }

    /// <summary>
    /// A hub has no ledger of its own: its list is its lines, its capabilities name no provider, schema or ledger, and its
    /// pages are served as on any host.
    /// </summary>
    [Fact]
    public async Task A_hub_lists_its_lines_and_answers_for_itself_with_no_ledger()
    {
        using var list = await SendAsync(hosts.Hub, HttpMethod.Get, "ledgers", null);
        using var own = await SendAsync(hosts.Hub, HttpMethod.Get, "capabilities", null);
        using var page = await hosts.Client.GetAsync(new Uri(hosts.Hub.Root, "/pb/acta/"), Ct);

        var items = JsonNode.Parse(await list.Content.ReadAsStringAsync(Ct))!["items"]!.AsArray();
        var capabilities = JsonNode.Parse(await own.Content.ReadAsStringAsync(Ct))!.AsObject();
        Assert.Equal("down,rd,us,wrong", string.Join(',', items.Select(item => item!["ledgerName"]!.GetValue<string>())));
        Assert.DoesNotContain(items, item => item!["isHome"]!.GetValue<bool>());
        Assert.True(capabilities.ContainsKey("provider") && capabilities.ContainsKey("schema") && capabilities.ContainsKey("ledger"));
        Assert.Null(capabilities["provider"]);
        Assert.Null(capabilities["schema"]);
        Assert.Null(capabilities["ledger"]);
        Assert.True(capabilities["controlsEnabled"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>The rest of what a mount serves on a hub: the list across its pages, an asset of the dashboard, and the answer to a route the API does not have.</summary>
    [Fact]
    public async Task A_hub_pages_its_list_and_serves_the_dashboards_assets()
    {
        using var first = await SendAsync(hosts.Hub, HttpMethod.Get, "ledgers?pageSize=3", null);
        var page = JsonNode.Parse(await first.Content.ReadAsStringAsync(Ct))!;
        using var rest = await SendAsync(
            hosts.Hub,
            HttpMethod.Get,
            $"ledgers?pageSize=3&cursor={page["nextCursor"]!.GetValue<string>()}",
            null
        );
        var last = JsonNode.Parse(await rest.Content.ReadAsStringAsync(Ct))!;
        var html = await hosts.Client.GetStringAsync(new Uri(hosts.Hub.Root, "/pb/acta/"), Ct);
        var asset = System.Text.RegularExpressions.Regex.Match(html, "assets/[^\"]+\\.js").Value;
        using var script = await hosts.Client.GetAsync(new Uri(hosts.Hub.Root, "/pb/acta/" + asset), Ct);
        using var unknown = await SendAsync(hosts.Hub, HttpMethod.Get, "typo", null);

        Assert.Equal("down,rd,us", string.Join(',', page["items"]!.AsArray().Select(item => item!["ledgerName"]!.GetValue<string>())));
        Assert.Equal("wrong", Assert.Single(last["items"]!.AsArray())!["ledgerName"]!.GetValue<string>());
        Assert.False(last["hasMore"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("Unknown endpoint.", (await ProblemAsync(unknown))["title"]!.GetValue<string>());
    }

    /// <summary>A hub mapped with the API alone answers the same: its list, the refusal with no name, and a request sent on.</summary>
    [Fact]
    public async Task A_hub_mapped_with_the_api_alone_routes_the_same()
    {
        var before = hosts.Us.Seen.Count;

        using var list = await SendAsync(hosts.HubApi, HttpMethod.Get, "ledgers", null);
        using var bare = await SendAsync(hosts.HubApi, HttpMethod.Get, "jobs", null);
        using var read = await SendAsync(hosts.HubApi, HttpMethod.Get, "jobs", null, (Ledger, "us"));

        var items = JsonNode.Parse(await list.Content.ReadAsStringAsync(Ct))!["items"]!.AsArray();
        Assert.Equal("down,rd,us,wrong", string.Join(',', items.Select(item => item!["ledgerName"]!.GetValue<string>())));
        Assert.Equal("ledger-required", (await ProblemAsync(bare))["reasonCode"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("/acta/api/v1/jobs", Assert.Single(hosts.Us.Seen.Skip(before)).RawTarget);
    }

    /// <summary>
    /// On a hub every route about a ledger needs the name of one: with none it is refused before the route runs, a name
    /// the hub has no line for is a mismatch, and a request another host sent on is never sent on again.
    /// </summary>
    [Fact]
    public async Task A_hub_refuses_a_request_that_names_no_ledger_of_its_lines()
    {
        var before = hosts.Us.Seen.Count;

        using var read = await SendAsync(hosts.Hub, HttpMethod.Get, "jobs", null);
        using var control = await SendAsync(hosts.Hub, HttpMethod.Post, $"jobs/{JobRef.New()}/cancel", "{}", (Confirm, "true"));
        using var unknown = await SendAsync(hosts.Hub, HttpMethod.Get, "jobs", null, (Ledger, "zz"));
        using var sentOn = await SendAsync(hosts.Hub, HttpMethod.Get, "jobs", null, (Ledger, "us"), ("X-Acta-Forwarded", "1"));

        var refused = await ProblemAsync(read);
        Assert.Equal(HttpStatusCode.BadRequest, read.StatusCode);
        Assert.Equal("ledger-required", refused["reasonCode"]!.GetValue<string>());
        Assert.StartsWith("This host has no ledger of its own.", refused["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("ledger-required", (await ProblemAsync(control))["reasonCode"]!.GetValue<string>());
        Assert.Equal("ledger-mismatch", (await ProblemAsync(unknown))["reasonCode"]!.GetValue<string>());
        Assert.Equal("ledger-mismatch", (await ProblemAsync(sentOn))["reasonCode"]!.GetValue<string>());
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    [Fact]
    public async Task A_hub_sends_a_request_on_to_the_ledger_it_names()
    {
        var job = await EnqueueOnUsAsync();
        var before = hosts.Us.Seen.Count;

        using var read = await SendAsync(hosts.Hub, HttpMethod.Get, $"jobs/{job}", null, (Ledger, "us"));
        using var cancel = await SendAsync(hosts.Hub, HttpMethod.Post, $"jobs/{job}/cancel", "{}", (Ledger, "us"), (Confirm, "true"));
        using var theirs = await SendAsync(hosts.Hub, HttpMethod.Get, "capabilities", null, (Ledger, "us"));

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal("us", Assert.Single(read.Headers.GetValues(Ledger)));
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        Assert.Equal("us", JsonNode.Parse(await theirs.Content.ReadAsStringAsync(Ct))!["ledger"]!["ledgerName"]!.GetValue<string>());
        Assert.Equal(
            $"/acta/api/v1/jobs/{job},/acta/api/v1/jobs/{job}/cancel,/acta/api/v1/capabilities",
            string.Join(',', hosts.Us.Seen.Skip(before).Select(seen => seen.RawTarget))
        );
    }

    /// <summary>
    /// A cursor names the last ledger of its page, so a page ends on a ledger the caller is shown. Home's lines sort down,
    /// rd, us, wrong after its own ledger. Two to a page, the first page shows the caller nothing and is passed over, and
    /// the second is cut after rd where the caller may not read us: no cursor names a ledger left out.
    /// </summary>
    [Theory]
    [InlineData("us", "rd")]
    [InlineData("rd", "us")]
    public async Task A_cursor_of_the_list_names_only_a_ledger_the_caller_may_read(string held, string other)
    {
        var holds = (Hosts.HoldsHeader, $":acta.read,{held}:acta.read");

        using var first = await SendAsync(hosts.HomePerm, HttpMethod.Get, "ledgers?pageSize=2", null, holds);
        var page = JsonNode.Parse(await first.Content.ReadAsStringAsync(Ct))!;
        var cursor = page["nextCursor"]!.GetValue<string>();
        using var rest = await SendAsync(hosts.HomePerm, HttpMethod.Get, $"ledgers?pageSize=2&cursor={cursor}", null, holds);
        var last = JsonNode.Parse(await rest.Content.ReadAsStringAsync(Ct))!;

        Assert.Equal(held, Assert.Single(page["items"]!.AsArray())!["ledgerName"]!.GetValue<string>());
        Assert.Equal(2, page["pageSize"]!.GetValue<int>());
        var names = Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(cursor));
        Assert.Contains($"\"{held}\"", names, StringComparison.Ordinal);
        Assert.DoesNotContain($"\"{other}\"", names, StringComparison.Ordinal);
        Assert.DoesNotContain("\"down\"", names, StringComparison.Ordinal);
        Assert.Empty(last["items"]!.AsArray());
        Assert.False(last["hasMore"]!.GetValue<bool>());
        Assert.Null(last["nextCursor"]);
    }

    [Fact]
    public async Task Home_answers_its_own_ledger_the_list_and_an_unknown_name_itself()
    {
        var before = hosts.Us.Seen.Count;

        using var own = await SendAsync(hosts.Home, HttpMethod.Get, $"jobs?jobNamespace={Namespace}", null, (Ledger, "home"));
        using var ledgers = await SendAsync(hosts.Home, HttpMethod.Get, "ledgers", null);
        using var unknown = await SendAsync(hosts.Home, HttpMethod.Get, "jobs", null, (Ledger, "nowhere"));

        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.False(own.Headers.Contains(Ledger));
        Assert.Equal(
            "home,down,rd,us,wrong",
            string.Join(',', (await ProblemAsync(ledgers))["items"]!.AsArray().Select(item => item!["ledgerName"]!.GetValue<string>()))
        );
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(RouteTable.LedgerMismatchReasonCode, (await ProblemAsync(unknown))["reasonCode"]!.GetValue<string>());
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    [Fact]
    public async Task A_list_comes_back_as_the_ledger_answered_it_marked_with_its_name()
    {
        var job = await EnqueueOnUsAsync();

        using var direct = await hosts.UsClient.GetAsync($"/acta/api/v1/jobs?jobNamespace={Namespace}", Ct);
        using var relayed = await SendAsync(hosts.Home, HttpMethod.Get, $"jobs?jobNamespace={Namespace}", null, (Ledger, "us"));

        var body = await relayed.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, relayed.StatusCode);
        Assert.Contains(job, body, StringComparison.Ordinal);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(await direct.Content.ReadAsStringAsync(Ct)), JsonNode.Parse(body)));
        Assert.Equal("us", relayed.Headers.GetValues(Ledger).Single());
        Assert.Equal("no-store", relayed.Headers.CacheControl!.ToString());
        Assert.Equal("application/json; charset=utf-8", relayed.Content.Headers.ContentType!.ToString());
    }

    /// <summary>
    /// The client sends the first part of a chunked enqueue body and the rest only once us has read the first part, so
    /// the request completes only if Home sends the body on as it arrives.
    /// </summary>
    [Fact]
    public async Task A_command_body_streams_to_the_ledger_as_it_arrives()
    {
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hosts.UsFirstBodyRead = firstRead;
        try
        {
            var content = new GatedContent(
                Encoding.UTF8.GetBytes($$"""{"jobNamespace":"{{Namespace}}","jobName":"echo","""),
                Encoding.UTF8.GetBytes("\"delaySeconds\":3600}"),
                firstRead.Task
            );
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var response = await SendContentAsync(hosts.Home, HttpMethod.Post, "jobs", content, (Ledger, "us")).WaitAsync(Guard, Ct);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.EndsWith("@us", (await ProblemAsync(response))["jobRef"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal("chunked", hosts.Us.Seen.Last().Header("Transfer-Encoding"));
        }
        finally
        {
            hosts.UsFirstBodyRead = null;
        }
    }

    /// <summary>
    /// us writes the first half of a payload and the rest only once the client has read that half through Home, so the
    /// read completes only if Home relays the body as it arrives.
    /// </summary>
    [Fact]
    public async Task A_payload_download_streams_back_as_it_arrives()
    {
        var text = new string('p', 256 * 1024);
        var job = await EnqueueOnUsAsync($$""","input":{"json":"{{text}}"}""");
        var expected = Encoding.UTF8.GetBytes($"\"{text}\"");
        var clientGotHalf = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hosts.UsResponseGate = clientGotHalf;
        try
        {
            using var request = Request(hosts.Home, HttpMethod.Get, $"jobs/{job}/input", null, (Ledger, "us"));
            using var response = await hosts.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct).WaitAsync(Guard, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await using var stream = await response.Content.ReadAsStreamAsync(Ct);
            var received = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, Ct).AsTask().WaitAsync(Guard, Ct)) > 0)
            {
                received.Write(buffer, 0, read);
                if (received.Length >= expected.Length / 2)
                {
                    clientGotHalf.TrySetResult();
                }
            }

            Assert.Equal(expected, received.ToArray());
            Assert.Equal("application/octet-stream", response.Content.Headers.ContentType!.ToString());
            Assert.Equal("1", response.Headers.GetValues("X-Acta-Payload-Format").Single());
        }
        finally
        {
            hosts.UsResponseGate = null;
        }
    }

    /// <summary>
    /// us cuts its connection after half a payload: the client sees a failed read, never a short body that looks whole, and
    /// Home logs the cut before it passes it on.
    /// </summary>
    [Fact]
    public async Task A_ledger_that_fails_mid_body_cuts_the_relayed_response()
    {
        var text = new string('q', 256 * 1024);
        var job = await EnqueueOnUsAsync($$""","input":{"json":"{{text}}"}""");
        var logged = hosts.Log.Entries.Count;
        hosts.UsCutAfterHalf = true;
        try
        {
            using var request = Request(hosts.Home, HttpMethod.Get, $"jobs/{job}/input", null, (Ledger, "us"));
            using var response = await hosts.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct).WaitAsync(Guard, Ct);
            var received = 0L;

            var failure = await Record.ExceptionAsync(async () =>
            {
                await using var stream = await response.Content.ReadAsStreamAsync(Ct);
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer, Ct).AsTask().WaitAsync(Guard, Ct)) > 0)
                {
                    received += read;
                }
            });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(failure is HttpRequestException or IOException, failure?.ToString());
            Assert.True(received < text.Length + 2);
            Assert.StartsWith("A request sent on to ledger (us) failed", LoggedOnce(logged).Message, StringComparison.Ordinal);
        }
        finally
        {
            hosts.UsCutAfterHalf = false;
        }
    }

    [Fact]
    public async Task A_binary_payload_keeps_its_format_header()
    {
        var bytes = new byte[] { 0, 1, 2, 254, 255 };
        var job = await EnqueueOnUsAsync($$""","input":{"base64":"{{Convert.ToBase64String(bytes)}}","formatId":2}""");

        using var response = await SendAsync(hosts.Home, HttpMethod.Get, $"jobs/{job}/input", null, (Ledger, "us"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("2", response.Headers.GetValues("X-Acta-Payload-Format").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync(Ct));
    }

    /// <summary>
    /// A control with no body acts on us with its defaults: a bare POST confirmed by the header, and a POST that declares
    /// JSON with no body and no confirmation header, which the JSON content type confirms on both hosts.
    /// </summary>
    [Fact]
    public async Task A_control_with_no_body_acts_on_the_ledger()
    {
        var bare = await EnqueueOnUsAsync();
        var declared = await EnqueueOnUsAsync();
        var empty = new ByteArrayContent([]);
        empty.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var bareResponse = await SendContentAsync(
            hosts.Home,
            HttpMethod.Post,
            $"jobs/{bare}/cancel",
            null,
            (Ledger, "us"),
            (Confirm, "true")
        );
        using var declaredResponse = await SendContentAsync(hosts.Home, HttpMethod.Post, $"jobs/{declared}/cancel", empty, (Ledger, "us"));

        Assert.Equal(HttpStatusCode.OK, bareResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, declaredResponse.StatusCode);
        foreach (var job in new[] { bare, declared })
        {
            using var state = await hosts.UsClient.GetAsync($"/acta/api/v1/jobs/{job}", Ct);
            Assert.Equal("cancelled", (await ProblemAsync(state))["status"]!.GetValue<string>());
        }
    }

    /// <summary>
    /// The ledger that stores a payload enforces the body ceiling. Home caps bodies at 1 KiB and us at 1 MiB: a 4 KiB
    /// enqueue is refused by Home for its own ledger and stored by us, and us refuses one past its own cap, declared or
    /// chunked.
    /// </summary>
    [Fact]
    public async Task The_body_ceiling_is_the_ledgers_that_stores_the_payload()
    {
        static string Enqueue(int size) =>
            $$$"""{"jobNamespace":"{{{Namespace}}}","jobName":"echo","delaySeconds":3600,"input":{"json":"{{{new string('x', size)}}}"}}""";
        var chunked = TestDashboardHost.UndeclaredContent(Enqueue(1200 * 1024));
        chunked.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var own = await SendAsync(hosts.Home, HttpMethod.Post, "jobs", Enqueue(4096), (Ledger, "home"));
        using var stored = await SendAsync(hosts.Home, HttpMethod.Post, "jobs", Enqueue(4096), (Ledger, "us"));
        using var declared = await SendAsync(hosts.Home, HttpMethod.Post, "jobs", Enqueue(1200 * 1024), (Ledger, "us"));
        using var undeclared = await SendContentAsync(hosts.Home, HttpMethod.Post, "jobs", chunked, (Ledger, "us"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, own.StatusCode);
        Assert.Equal(HttpStatusCode.Created, stored.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, declared.StatusCode);
        Assert.Equal("us", declared.Headers.GetValues(Ledger).Single());
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, undeclared.StatusCode);
    }

    [Theory]
    [InlineData("definitions/ledger-forward/a%2Fb%20c%2fd%41")]
    [InlineData("definitions/ledger-forward/%7Bx%7D%3B%40us")]
    [InlineData("jobs?jobNamespace=a%20b%2Fc&jobName=x+y%41&jobName=%26")]
    [InlineData("jobs/job_00000000000000000000000000%40us")]
    [InlineData("definitions/ledger-forward/a%23b")]
    [InlineData("definitions/ledger-forward/a%5Cb")]
    [InlineData("definitions/ledger-forward/a\\b")]
    public async Task An_escaped_target_arrives_at_the_ledger_byte_for_byte(string below)
    {
        var sent = "/acta/api/v1/" + below;
        var before = hosts.Us.Seen.Count;

        await RawGetAsync(hosts.Home.Root, sent, (Ledger, "us"));

        Assert.Equal(new[] { sent }, hosts.Us.Seen.Skip(before).Select(seen => seen.RawTarget));
    }

    /// <summary>
    /// The dashboard's mount, with /api before the version, under a path base: the target is cut at the version all the
    /// same, so us receives its own mount's path and nothing of Home's, and the Location of a job us stored reads under
    /// Home's mount.
    /// </summary>
    [Fact]
    public async Task Another_mount_under_a_path_base_cuts_the_target_at_the_version()
    {
        var before = hosts.Us.Seen.Count;

        var (status, _) = await RawGetAsync(
            hosts.HomeDash.Root,
            "/pb/acta/api/v1/definitions/ledger-forward/a%2Fb%20c/events?pageSize=%35",
            (Ledger, "us")
        );
        var (own, _) = await RawGetAsync(hosts.HomeDash.Root, "/pb/acta/api/v1/jobs", (Ledger, "home"));

        Assert.Equal(200, own);
        Assert.NotEqual(502, status);
        Assert.Equal(
            "/acta/api/v1/definitions/ledger-forward/a%2Fb%20c/events?pageSize=%35",
            Assert.Single(hosts.Us.Seen.Skip(before)).RawTarget
        );

        using var enqueued = await SendAsync(
            hosts.HomeDash,
            HttpMethod.Post,
            "jobs",
            $$"""{"jobNamespace":"{{Namespace}}","jobName":"echo","delaySeconds":3600}""",
            (Ledger, "us")
        );

        Assert.Equal(HttpStatusCode.Created, enqueued.StatusCode);
        var job = (await ProblemAsync(enqueued))["jobRef"]!.GetValue<string>();
        Assert.Equal($"/pb/acta/api/v1/jobs/{job}", enqueued.Headers.Location!.OriginalString);
    }

    /// <summary>
    /// Home's own route table and query check run before anything is sent, so a request is held to Home's API: a query
    /// name or a route Home does not map is refused by Home whatever us would take.
    /// </summary>
    [Fact]
    public async Task Homes_route_table_and_declared_query_hold_a_request_for_another_ledger()
    {
        var before = hosts.Us.Seen.Count;

        using var query = await SendAsync(hosts.Home, HttpMethod.Get, "jobs?notYetDeclared=1", null, (Ledger, "us"));
        using var route = await SendAsync(hosts.Home, HttpMethod.Get, "routes-only-a-newer-us-maps", null, (Ledger, "us"));

        Assert.Equal(HttpStatusCode.BadRequest, query.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, route.StatusCode);
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    /// <summary>A target Home's server or its route table refuses reaches no ledger: a fragment mark, an empty segment.</summary>
    [Theory]
    [InlineData("jobs?jobName=a#b")]
    [InlineData("definitions/ledger-forward/a#b/events")]
    [InlineData("definitions//ledger-forward/a")]
    [InlineData("v1/jobs")]
    public async Task A_target_home_does_not_route_is_not_sent_on(string below)
    {
        var before = hosts.Us.Seen.Count;

        var (status, _) = await RawGetAsync(hosts.Home.Root, "/acta/api/v1/" + below, (Ledger, "us"));

        Assert.InRange(status, 400, 404);
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    /// <summary>A target in absolute form, as a client sends a proxy, is cut after its host and arrives as written.</summary>
    [Fact]
    public async Task A_target_in_absolute_form_arrives_at_the_ledger_as_written()
    {
        var below = "/acta/api/v1/definitions/ledger-forward/a%20b%2561/events?pageSize=%35";
        var before = hosts.Us.Seen.Count;

        var (_, answer) = await RawGetAsync(hosts.Home.Root, $"http://{hosts.Home.Root.Authority}{below}", (Ledger, "us"));

        Assert.True(hosts.Us.Seen.Count == before + 1, answer);
        Assert.Equal(below, hosts.Us.Seen.Last().RawTarget);
    }

    /// <summary>
    /// A middleware of Home's rewrote the path before routing, so the route Home matched and checked is not the one the
    /// target as written names: nothing is sent on.
    /// </summary>
    [Fact]
    public async Task A_path_the_host_rewrote_is_not_sent_on()
    {
        var before = hosts.Us.Seen.Count;

        using var rewritten = await SendAsync(
            hosts.Home,
            HttpMethod.Get,
            "jobs",
            null,
            (Ledger, "us"),
            (Hosts.RewriteHeader, "/acta/api/v1/workers")
        );
        using var own = await SendAsync(
            hosts.Home,
            HttpMethod.Get,
            "jobs",
            null,
            (Ledger, "home"),
            (Hosts.RewriteHeader, "/acta/api/v1/workers")
        );

        Assert.Equal(HttpStatusCode.BadRequest, rewritten.StatusCode);
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    /// <summary>The caller's own malformed body, here a chunk with no size, is the caller's 400 and not a ledger that did not answer.</summary>
    [Fact]
    public async Task A_malformed_body_is_the_callers_error()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(hosts.Home.Root.Host, hosts.Home.Root.Port, Ct);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(
            Encoding.ASCII.GetBytes(
                $"POST /acta/api/v1/jobs HTTP/1.1\r\nHost: {hosts.Home.Root.Authority}\r\nConnection: close\r\n{Ledger}: us\r\n"
                    + "Content-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\nnot-a-size\r\n"
            ),
            Ct
        );
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var answer = await reader.ReadToEndAsync(Ct).WaitAsync(Guard, Ct);

        Assert.StartsWith("HTTP/1.1 400", answer, StringComparison.Ordinal);
    }

    /// <summary>
    /// The server removes a dot segment from the path it routes, so the target as written would reach another route at us
    /// than the one Home checked.
    /// </summary>
    [Theory]
    [InlineData("definitions/x/../ledger-forward/echo")]
    [InlineData("definitions/x/%2e%2e/ledger-forward/echo")]
    [InlineData("definitions/x/.%2E/ledger-forward/echo")]
    [InlineData("definitions/ledger-forward/./echo")]
    public async Task A_target_with_a_dot_segment_is_refused_there(string below)
    {
        var before = hosts.Us.Seen.Count;

        var (status, _) = await RawGetAsync(hosts.Home.Root, "/acta/api/v1/" + below, (Ledger, "us"));

        Assert.Equal(400, status);
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    /// <summary>
    /// Of the caller's headers the ledger receives the listed ones and no other: no cookie, no trace context, no address
    /// of the caller. Of the ledger's, the caller receives none it set for itself, and no cookie is kept for the next
    /// request, though us sets one on every answer.
    /// </summary>
    [Fact]
    public async Task Only_the_listed_headers_cross_in_either_direction()
    {
        var job = await EnqueueOnUsAsync();
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        var before = hosts.Us.Seen.Count;

        using var response = await SendAsync(
            hosts.Home,
            HttpMethod.Post,
            $"jobs/{job}/cancel",
            """{"reasonMessage":"headers"}""",
            (Ledger, "us"),
            (Confirm, "true"),
            ("Accept", "application/json"),
            ("Authorization", "Bearer alice"),
            ("Cookie", "session=1"),
            ("X-Custom", "1"),
            ("X-Forwarded-For", "203.0.113.9"),
            ("Accept-Encoding", "gzip"),
            ("Accept-Language", "sl"),
            ("traceparent", "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"),
            ("X-Acta-Payload-Format", "9")
        );

        var seen = Assert.Single(hosts.Us.Seen.Skip(before));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            new[] { "Accept", "Authorization", "Content-Length", "Content-Type", "Host", Confirm, "X-Acta-Forwarded", Ledger }.Order(
                StringComparer.OrdinalIgnoreCase
            ),
            seen.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase
        );
        Assert.Equal("Bearer alice", seen.Header("Authorization"));
        Assert.Equal("1", seen.Header("X-Acta-Forwarded"));
        Assert.False(response.Headers.Contains("X-Us-Only"));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Equal("us", response.Headers.GetValues(Ledger).Single());

        // The ledger authenticated the caller's own credential, so the event it wrote names the caller.
        using var events = await hosts.UsClient.GetAsync($"/acta/api/v1/jobs/{job}/events", Ct);
        Assert.Contains((await ProblemAsync(events))["items"]!.AsArray(), item => item!["actor"]?.GetValue<string>() == "alice");
    }

    /// <summary>
    /// The caller's Authorization header goes on as it came, and none when the caller sent none. A host that sets
    /// ConfigureLedgerRequest sends what the hook put in its place.
    /// </summary>
    [Fact]
    public async Task The_credential_sent_on_is_the_callers_or_the_hooks()
    {
        var before = hosts.Us.Seen.Count;

        using var none = await SendAsync(hosts.HomeDash, HttpMethod.Get, "jobs", null, (Ledger, "us"));
        using var callers = await SendAsync(
            hosts.HomeDash,
            HttpMethod.Get,
            "jobs",
            null,
            (Ledger, "us"),
            ("Authorization", "Bearer alice")
        );
        using var hooks = await SendAsync(
            hosts.HomeDash,
            HttpMethod.Get,
            "jobs",
            null,
            (Ledger, "us"),
            ("Authorization", "Bearer alice"),
            (Hosts.HookHeader, "1")
        );

        Assert.All([none, callers, hooks], response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Equal(
            new[] { null, "Bearer alice", "Bearer service" },
            hosts.Us.Seen.Skip(before).Select(seen => seen.Header("Authorization"))
        );
    }

    /// <summary>
    /// A hook that throws is the 502 of the ledger the request is for, whatever it throws: a timeout there is not the
    /// database's 503. Home logs it once, and the ledger receives nothing.
    /// </summary>
    [Theory]
    [InlineData(nameof(TimeoutException))]
    [InlineData(nameof(InvalidOperationException))]
    public async Task A_hook_that_throws_is_the_502_and_sends_nothing(string thrown)
    {
        var before = hosts.Us.Seen.Count;
        var logged = hosts.Log.Entries.Count;

        using var response = await SendAsync(hosts.HomeDash, HttpMethod.Get, "jobs", null, (Ledger, "us"), (Hosts.HookHeader, thrown));

        var body = await ProblemAsync(response);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(RouteTable.LedgerUnreachableReasonCode, body["reasonCode"]!.GetValue<string>());
        Assert.Equal("The request for ledger 'us' could not be prepared.", body["detail"]!.GetValue<string>());
        Assert.Equal(before, hosts.Us.Seen.Count);
        Assert.Equal(LogLevel.Warning, LoggedOnce(logged).Level);
    }

    /// <summary>The header names one ledger: sent twice, or with no value, the request is refused as malformed, with no reason code.</summary>
    [Theory]
    [InlineData("home", "home")]
    [InlineData("home", "us")]
    [InlineData("")]
    public async Task A_header_that_does_not_name_one_ledger_is_refused(params string[] values)
    {
        var before = hosts.Us.Seen.Count;

        var (status, answer) = await RawGetAsync(hosts.Home.Root, "/acta/api/v1/jobs", [.. values.Select(value => (Ledger, value))]);

        Assert.Equal(400, status);
        Assert.Contains(Ledger + " names one ledger.", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("reasonCode", answer, StringComparison.Ordinal);
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    [Fact]
    public async Task A_request_another_host_sent_on_is_never_sent_on_again()
    {
        var before = hosts.Us.Seen.Count;

        using var other = await SendAsync(hosts.Home, HttpMethod.Get, "jobs", null, (Ledger, "us"), ("X-Acta-Forwarded", "1"));
        using var own = await SendAsync(hosts.Home, HttpMethod.Get, "jobs", null, (Ledger, "home"), ("X-Acta-Forwarded", "1"));

        Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
        Assert.Equal(RouteTable.LedgerMismatchReasonCode, (await ProblemAsync(other))["reasonCode"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(before, hosts.Us.Seen.Count);
    }

    /// <summary>The URL of the line named <c>wrong</c> is us's, whose ledger is not <c>wrong</c>: us refuses, and Home relays that.</summary>
    [Fact]
    public async Task A_url_with_another_ledger_behind_it_is_refused_by_that_ledger()
    {
        var before = hosts.Us.Seen.Count;

        using var response = await SendAsync(hosts.Home, HttpMethod.Get, "jobs", null, (Ledger, "wrong"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(RouteTable.LedgerMismatchReasonCode, (await ProblemAsync(response))["reasonCode"]!.GetValue<string>());
        Assert.Equal("wrong", response.Headers.GetValues(Ledger).Single());
        Assert.Equal(before + 1, hosts.Us.Seen.Count);
    }

    /// <summary>The connection the ledger drops is the 502, and Home logs it once as a warning, naming the ledger.</summary>
    [Fact]
    public async Task A_ledger_that_does_not_answer_is_the_502_of_its_own_reason()
    {
        var logged = hosts.Log.Entries.Count;

        using var response = await SendAsync(hosts.Home, HttpMethod.Get, "jobs", null, (Ledger, "down"));

        var body = await ProblemAsync(response);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(RouteTable.LedgerUnreachableReasonCode, body["reasonCode"]!.GetValue<string>());
        Assert.Equal("Ledger unreachable.", body["title"]!.GetValue<string>());
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.False(response.Headers.Contains(Ledger));
        var line = LoggedOnce(logged);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.StartsWith("A request sent on to ledger (down) failed", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_redirect_from_the_ledger_is_502_and_its_target_never_sees_the_credential()
    {
        var beforeRedirector = hosts.Redirector.Seen.Count;
        var beforeThird = hosts.Third.Seen.Count;
        var logged = hosts.Log.Entries.Count;

        using var response = await SendAsync(hosts.Home, HttpMethod.Get, "jobs", null, (Ledger, "rd"), ("Authorization", "Bearer s3cret"));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(RouteTable.LedgerUnreachableReasonCode, (await ProblemAsync(response))["reasonCode"]!.GetValue<string>());
        Assert.Null(response.Headers.Location);
        Assert.Equal("Bearer s3cret", Assert.Single(hosts.Redirector.Seen.Skip(beforeRedirector)).Header("Authorization"));
        Assert.Equal(beforeThird, hosts.Third.Seen.Count);
        var line = LoggedOnce(logged).Message;
        Assert.Contains("(rd)", line, StringComparison.Ordinal);
        Assert.Contains("(307)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_content_coding_of_the_ledgers_answer_crosses_with_the_body()
    {
        // The answer's bytes cross untouched, so a caller told nothing of their coding would read gzip as JSON.
        using var packed = new MemoryStream();
        await using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            await gzip.WriteAsync("""{"items":[]}"""u8.ToArray(), Ct);
        }

        using var ledger = new AnsweringHandler(() =>
        {
            var content = new ByteArrayContent(packed.ToArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add("gzip");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddActa(j => j.AddLedger("peer", l => l.UseApi("http://127.0.0.1/acta/api")));
        await using var hub = builder.Build();
        hub.MapActaApi("/acta/api", o => o.Advanced.LedgerHttpHandler = ledger);
        await hub.StartAsync(Ct);

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(hub.Urls.Single()), "/acta/api/v1/jobs"));
        request.Headers.Add(Ledger, "peer");
        using var response = await hosts.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["gzip"], response.Content.Headers.ContentEncoding);
        Assert.Equal(packed.ToArray(), await response.Content.ReadAsByteArrayAsync(Ct));
    }

    /// <summary>A ledger that is no host: every request sent to it gets <paramref name="answer"/>.</summary>
    private sealed class AnsweringHandler(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(answer());
    }

    /// <summary>The one line Acta.AspNetCore wrote since the fact counted the lines.</summary>
    private (string Category, LogLevel Level, string Message) LoggedOnce(int before) =>
        Assert.Single(hosts.Log.Entries.Skip(before), entry => entry.Category == "Acta.AspNetCore");

    // A job on us that stays ready, by its bare ref.
    private async Task<string> EnqueueOnUsAsync(string extra = "")
    {
        using var content = new StringContent(
            $$"""{"jobNamespace":"{{Namespace}}","jobName":"echo","delaySeconds":3600{{extra}}}""",
            Encoding.UTF8,
            "application/json"
        );
        using var response = await hosts.UsClient.PostAsync("/acta/api/v1/jobs", content, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ProblemAsync(response))["jobRef"]!.GetValue<string>().Split('@')[0];
    }

    private static HttpRequestMessage Request(
        Listener host,
        HttpMethod method,
        string below,
        HttpContent? content,
        params (string Name, string Value)[] headers
    )
    {
        var request = new HttpRequestMessage(method, new Uri(host.Root, host.Api + below)) { Content = content };
        foreach (var (name, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }

        return request;
    }

    private Task<HttpResponseMessage> SendAsync(
        Listener host,
        HttpMethod method,
        string below,
        string? json,
        params (string Name, string Value)[] headers
    ) => SendContentAsync(host, method, below, json is null ? null : new StringContent(json, Encoding.UTF8, "application/json"), headers);

    private async Task<HttpResponseMessage> SendContentAsync(
        Listener host,
        HttpMethod method,
        string below,
        HttpContent? content,
        params (string Name, string Value)[] headers
    )
    {
        using var request = Request(host, method, below, content, headers);
        return await hosts.Client.SendAsync(request, Ct);
    }

    private static async Task<JsonObject> ProblemAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject();

    // A GET written to the socket by hand, so no client library touches the target.
    private static async Task<(int Status, string Answer)> RawGetAsync(
        Uri root,
        string target,
        params (string Name, string Value)[] headers
    )
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(root.Host, root.Port, Ct);
        await using var stream = tcp.GetStream();
        var head = new StringBuilder($"GET {target} HTTP/1.1\r\nHost: {root.Authority}\r\nConnection: close\r\n");
        foreach (var (name, value) in headers)
        {
            head.Append($"{name}: {value}\r\n");
        }

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.Append("\r\n").ToString()), Ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var all = await reader.ReadToEndAsync(Ct).WaitAsync(Guard, Ct);
        return (int.Parse(all.Split(' ', 3)[1], System.Globalization.CultureInfo.InvariantCulture), all);
    }

    /// <summary>A chunked body whose second part is written only once <paramref name="gate"/> completes.</summary>
    private sealed class GatedContent(byte[] first, byte[] rest, Task gate) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(first);
            await stream.FlushAsync();
            await gate.WaitAsync(Guard);
            await stream.WriteAsync(rest);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    public sealed record Seen(string Method, string RawTarget, Dictionary<string, string> Headers)
    {
        public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
    }

    /// <summary>One listening host: its scheme and authority, the path of its API's version root, and every request that reached it.</summary>
    public sealed class Listener(WebApplication app, Uri root, string api, string? databasePath, ConcurrentQueue<Seen> seen)
    {
        public WebApplication App { get; } = app;

        public Uri Root { get; } = root;

        public string Api { get; } = api;

        public string? DatabasePath { get; } = databasePath;

        public ConcurrentQueue<Seen> Seen { get; } = seen;
    }

    public sealed class Hosts : IAsyncLifetime
    {
        /// <summary>What the caller holds on <see cref="HomePerm"/>, as <c>ledger:permission</c> entries.</summary>
        public const string HoldsHeader = "X-Test-Holds";

        /// <summary>The path <see cref="Home"/> rewrites the request to before it routes it.</summary>
        public const string RewriteHeader = "X-Test-Rewrite";

        /// <summary>
        /// Asks <see cref="HomeDash"/>'s hook to replace the credential, or, holding an exception's type name, to throw it.
        /// </summary>
        public const string HookHeader = "X-Test-Hook";

        public Listener Us { get; private set; } = null!;
        public Listener Home { get; private set; } = null!;
        public Listener HomeOff { get; private set; } = null!;
        public Listener HomePerm { get; private set; } = null!;
        public Listener HomeDash { get; private set; } = null!;

        /// <summary>A host with the lines and no provider, mapped with the dashboard under a path base.</summary>
        public Listener Hub { get; private set; } = null!;

        /// <summary>The same hub mapped with the API alone.</summary>
        public Listener HubApi { get; private set; } = null!;
        public Listener Redirector { get; private set; } = null!;
        public Listener Third { get; private set; } = null!;
        public HttpClient Client { get; } = new();
        public HttpClient UsClient { get; private set; } = null!;

        /// <summary>The lines <see cref="Home"/> and <see cref="HomeDash"/> write.</summary>
        internal RecordingLoggerProvider Log { get; } = new();

        private readonly DroppingListener _down = new();

        // Set by one fact at a time.
        public TaskCompletionSource? UsFirstBodyRead { get; set; }
        public TaskCompletionSource? UsResponseGate { get; set; }
        public bool UsCutAfterHalf { get; set; }

        public async ValueTask InitializeAsync()
        {
            Third = await StartPlainAsync(_ => Task.CompletedTask);
            Redirector = await StartPlainAsync(http =>
            {
                http.Response.StatusCode = StatusCodes.Status307TemporaryRedirect;
                http.Response.Headers.Location = new Uri(Third.Root, "/stolen").AbsoluteUri;
                return Task.CompletedTask;
            });

            Us = await StartActaAsync("us", pipeline: (app, seen) => app.Use((http, next) => UsMiddleware(http, next, seen)));
            UsClient = new HttpClient { BaseAddress = Us.Root };
            UsClient.DefaultRequestHeaders.Add(Ledger, "us");

            var us = new Uri(Us.Root, "/acta/api").AbsoluteUri;
            void Lines(IActaBuilder j)
            {
                j.AddLedger("us", l => l.UseApi(us));
                j.AddLedger("wrong", l => l.UseApi(us + "/"));
                j.AddLedger("down", l => l.UseApi(_down.Url));
                j.AddLedger("rd", l => l.UseApi(new Uri(Redirector.Root, "/acta/api").AbsoluteUri));
            }

            Home = await StartActaAsync(
                "home",
                Lines,
                jobs: o => o.Advanced.MaxInlinePayloadBytes = 1024,
                services: builder => builder.Logging.AddProvider(Log),
                pipeline: (app, _) =>
                {
                    app.Use(
                        (http, next) =>
                        {
                            if (http.Request.Headers[RewriteHeader] is [{ } path])
                            {
                                http.Request.Path = path;
                            }

                            return next(http);
                        }
                    );
                    app.UseRouting();
                }
            );
            HomeOff = await StartActaAsync("home", Lines, o => o.EnableControls = false, group: "/outer/v1");
            HomeDash = await StartActaAsync(
                "home",
                Lines,
                o =>
                    o.ConfigureLedgerRequest = (http, request) =>
                    {
                        switch (http.Request.Headers[HookHeader].ToString())
                        {
                            case "":
                                break;
                            case nameof(TimeoutException):
                                throw new TimeoutException("The token service did not answer.");
                            case nameof(InvalidOperationException):
                                throw new InvalidOperationException("No token for this ledger.");
                            default:
                                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "service");
                                break;
                        }

                        return Task.CompletedTask;
                    },
                services: builder => builder.Logging.AddProvider(Log),
                dashboardUnderPathBase: true
            );
            Hub = await StartActaAsync(null, Lines, dashboardUnderPathBase: true);
            HubApi = await StartActaAsync(null, Lines);
            HomePerm = await StartActaAsync(
                "home",
                Lines,
                o => o.RequirePermissions = true,
                services: builder =>
                    builder.Services.AddAuthorization(options =>
                    {
                        foreach (var permission in PermissionFilter.Permissions)
                        {
                            options.AddPolicy(permission, rule =>
                                rule.RequireAssertion(context =>
                                    context.Resource is HttpContext http
                                    && http.Request.Headers[HoldsHeader]
                                        .ToString()
                                        .Split(',')
                                        .Contains($"{http.Request.Headers[Ledger]}:{permission}")
                                )
                            );
                        }
                    }),
                pipeline: (app, _) => app.Use((http, next) => next(As(http, "operator")))
            );
        }

        private static HttpContext As(HttpContext http, string name)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], "Test"));
            return http;
        }

        // us records each request, answers with a header and a cookie of its own, and takes a bearer token's text as the
        // caller's name.
        private async Task UsMiddleware(HttpContext http, RequestDelegate next, ConcurrentQueue<Seen> seen)
        {
            seen.Enqueue(Record(http));
            http.Response.OnStarting(() =>
            {
                http.Response.Headers["X-Us-Only"] = "1";
                http.Response.Headers.SetCookie = "us=1";
                return Task.CompletedTask;
            });
            if (
                http.Request.Headers.Authorization.ToString() is var credential
                && credential.StartsWith("Bearer ", StringComparison.Ordinal)
            )
            {
                As(http, credential["Bearer ".Length..]);
            }

            var input = http.Request.Path.Value!.EndsWith("/input", StringComparison.Ordinal);
            if (UsFirstBodyRead is { } read && HttpMethods.IsPost(http.Request.Method))
            {
                http.Request.Body = new FirstReadSignal(http.Request.Body, read);
            }

            if (UsResponseGate is { } gate && input)
            {
                http.Response.Body = new GatedWrite(http.Response.Body, gate.Task);
            }

            if (UsCutAfterHalf && input)
            {
                http.Response.Body = new GatedWrite(http.Response.Body, Task.CompletedTask, http.Abort);
            }

            await next(http);
        }

        private static Seen Record(HttpContext http) =>
            new(
                http.Request.Method,
                http.Features.Get<IHttpRequestFeature>()!.RawTarget,
                http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)
            );

        private static async Task<Listener> StartPlainAsync(Func<HttpContext, Task> answer)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            var seen = new ConcurrentQueue<Seen>();
            app.Run(http =>
            {
                seen.Enqueue(Record(http));
                return answer(http);
            });
            await app.StartAsync();
            return new Listener(app, new Uri(app.Urls.Single()), "/", null, seen);
        }

        // A null ledger name starts a hub: the lines and no provider.
        private static async Task<Listener> StartActaAsync(
            string? ledgerName,
            Action<IActaBuilder>? lines = null,
            Action<ActaEndpointOptions>? configure = null,
            Action<WebApplicationBuilder>? services = null,
            Action<WebApplication, ConcurrentQueue<Seen>>? pipeline = null,
            Action<JobsOptions>? jobs = null,
            bool dashboardUnderPathBase = false,
            string group = ""
        )
        {
            var path = Path.Combine(Path.GetTempPath(), $"acta-ledger-forward-{Guid.NewGuid():N}.db");
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddActa(j =>
            {
                lines?.Invoke(j);
                if (ledgerName is null)
                {
                    return;
                }

                j.UseSqlite(o =>
                {
                    o.ConnectionString = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
                    o.MigrateOnStartup = true;
                    o.LedgerName = ledgerName;
                });
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
            });
            builder.Services.Configure<JobsOptions>(o =>
            {
                o.Advanced.RunSystemJobs = false;
                jobs?.Invoke(o);
            });
            services?.Invoke(builder);
            var app = builder.Build();
            var seen = new ConcurrentQueue<Seen>();
            pipeline?.Invoke(app, seen);
            void Options(ActaEndpointOptions o)
            {
                o.EnableControls = true;
                configure?.Invoke(o);
            }

            if (dashboardUnderPathBase)
            {
                // The dashboard's mount puts /api before the version, and the path base puts /pb before the mount.
                app.UsePathBase("/pb");
                app.UseRouting();
                app.MapActa("/acta", Options);
            }
            else
            {
                app.MapGroup(group).MapActaApi("/acta/api", Options);
            }

            await app.StartAsync();
            return new Listener(app, new Uri(app.Urls.Single()), (dashboardUnderPathBase ? "/pb" : group) + "/acta/api/v1/", path, seen);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            UsClient?.Dispose();
            _down.Dispose();
            Listener?[] all = [Home, HomeOff, HomePerm, HomeDash, Hub, HubApi, Us, Redirector, Third];
            foreach (var host in all.OfType<Listener>())
            {
                await host.App.StopAsync(CancellationToken.None);
                await host.App.DisposeAsync();
            }

            SqliteConnection.ClearAllPools();
            foreach (var path in all.Select(host => host?.DatabasePath).OfType<string>())
            {
                foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                {
                    File.Delete(file);
                }
            }
        }
    }

    private sealed class FirstReadSignal(Stream inner, TaskCompletionSource read) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Signal(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Signal(await inner.ReadAsync(buffer, cancellationToken));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Signal(int count)
        {
            if (count > 0)
            {
                read.TrySetResult();
            }

            return count;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Writes the first half of the first write, flushes it, and writes the rest once the gate opens, or cuts the connection there.
    private sealed class GatedWrite(Stream inner, Task gate, Action? cut = null) : Stream
    {
        private bool _split;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_split || buffer.Length < 2)
            {
                await inner.WriteAsync(buffer, cancellationToken);
                return;
            }

            _split = true;
            var half = buffer.Length / 2;
            await inner.WriteAsync(buffer[..half], cancellationToken);
            await inner.FlushAsync(cancellationToken);
            if (cut is not null)
            {
                cut();
                return;
            }

            await gate.WaitAsync(Guard, cancellationToken);
            await inner.WriteAsync(buffer[half..], cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
