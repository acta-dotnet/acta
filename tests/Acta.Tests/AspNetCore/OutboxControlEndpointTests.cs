using System.Net;
using System.Net.Http.Json;
using System.Text;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// Outbox control endpoint behavior over the in-process host: verb dispatch to
/// <see cref="IOutbox"/>, the accepted/rejected/not-found status mapping (202/409/404), the
/// confirmation, and the actor pass-through from the authenticated principal. The fake
/// accepts for "billing", reports not-found for "missing", and rejected for "rejected".
/// </summary>
public sealed class OutboxControlEndpointTests
{
    private const string Confirm = "X-Acta-Control";

    private static Task<(WebApplication App, HttpClient Client)> StartWithControlsAsync(FakeOperations? fakes = null) =>
        TestDashboardHost.StartAsync(options => options.EnableControls = true, fakes: fakes);

    private static HttpRequestMessage Post(string verb, string jobNamespace = "billing", object? body = null, bool confirm = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/outbox/{jobNamespace}/{verb}");
        if (confirm)
        {
            request.Headers.Add(Confirm, "true");
        }
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return request;
    }

    [Theory]
    [InlineData("requeue")]
    [InlineData("discard")]
    public async Task Each_verb_dispatches_to_the_outbox_facade_and_answers_202(string verb)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var ids = new[] { FakeOutbox.QuarantinedId };
        var response = await client.SendAsync(
            Post(verb, body: new { jobRefs = ids, reasonMessage = "fixed the route" }),
            TestContext.Current.CancellationToken
        );
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains("\"action\":\"accepted\"", body);
        var call = Assert.Single(fakes.Outbox.ControlCalls);
        Assert.Equal(verb, call.Verb);
        Assert.Equal("billing", call.JobNamespace);
        Assert.Equal(ids, call.JobRefs);
        Assert.False(call.All);
        Assert.Equal("fixed the route", call.Reason);
    }

    [Fact]
    public async Task A_discard_with_all_targets_every_quarantined_row()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            Post("discard", body: new { all = true, reasonMessage = "poison payloads" }),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var call = Assert.Single(fakes.Outbox.ControlCalls);
        Assert.Null(call.JobRefs);
        Assert.True(call.All);
        Assert.Equal("poison payloads", call.Reason);
    }

    [Fact]
    public async Task A_discard_with_ids_and_all_false_deletes_the_named_rows()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var ids = new[] { FakeOutbox.QuarantinedId };
        var response = await client.SendAsync(
            Post("discard", body: new { jobRefs = ids, all = false }),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var call = Assert.Single(fakes.Outbox.ControlCalls);
        Assert.Equal(ids, call.JobRefs);
        Assert.False(call.All);
    }

    // A discard deletes what it names: no ids and no all, or both, is refused before anything parks.
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"reasonMessage":"cleanup"}""")]
    [InlineData("""{"all":false}""")]
    [InlineData("""{"jobRefs":["job_0000000000000000000000000000000a"],"all":true}""")]
    public async Task A_discard_without_exactly_one_of_jobRefs_and_all_is_400(string json)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var request = Post("discard");
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("jobRefs", body);
        Assert.Contains("all: true", body);
        Assert.Empty(fakes.Outbox.ControlCalls);
    }

    [Theory]
    [InlineData("requeue")]
    [InlineData("discard")]
    public async Task A_job_ref_that_is_not_a_string_is_400(string verb)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var request = Post(verb);
        request.Content = new StringContent("""{"jobRefs":[123]}""", Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("is not valid at '$.jobRefs[0]'", body, StringComparison.Ordinal);
        Assert.Empty(fakes.Outbox.ControlCalls);
    }

    [Fact]
    public async Task A_discard_without_a_body_is_refused()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Post("discard"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(fakes.Outbox.ControlCalls);
    }

    [Fact]
    public async Task A_bare_requeue_targets_every_quarantined_row_with_no_reason()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Post("requeue"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var call = Assert.Single(fakes.Outbox.ControlCalls);
        Assert.Null(call.JobRefs);
        Assert.Null(call.Reason);
    }

    [Fact]
    public async Task Rejection_answers_409_and_carries_the_pending_park_instant()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(Post("requeue", jobNamespace: "rejected"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("\"action\":\"rejected\"", body);
        Assert.Contains("\"pendingSinceUtc\":\"2026-06-12T07:30:00", body);
    }

    [Fact]
    public async Task Missing_relay_slot_answers_404()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(
            Post("discard", jobNamespace: "missing", body: new { all = true }),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Missing_confirmation_is_400_and_nothing_dispatches()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var noConfirm = await client.SendAsync(Post("requeue", confirm: false), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, noConfirm.StatusCode);
        Assert.Empty(fakes.Outbox.ControlCalls);
    }

    // The actor is the authenticated principal: a body that names one is refused, not quietly ignored.
    [Fact]
    public async Task Actor_comes_from_the_authenticated_principal_not_the_body()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAuthenticatedAsync(
            "marko",
            options => options.EnableControls = true,
            fakes: fakes
        );
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var spoofed = await client.SendAsync(Post("requeue", body: new { actor = "spoofed" }), ct);
        var plain = await client.SendAsync(Post("requeue"), ct);

        Assert.Equal(HttpStatusCode.BadRequest, spoofed.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, plain.StatusCode);
        Assert.Equal("marko", Assert.Single(fakes.Outbox.ControlCalls).Actor);
    }

    [Fact]
    public async Task Controls_off_answers_the_outbox_verbs_403()
    {
        var (app, client) = await TestDashboardHost.StartAsync();
        await using var _ = app;

        var response = await client.SendAsync(Post("requeue"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Undeclared_body_is_415_and_never_widens_the_requeue_to_every_row()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        // No Content-Length, no Content-Type, a real scoped body: read as "no body" it would mean null
        // jobRefs, which the requeue reads as "every quarantined row". The 415 is the route's
        // already-declared answer to a body it cannot parse, and nothing dispatches.
        var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/outbox/billing/requeue")
        {
            Content = TestDashboardHost.UndeclaredContent("{\"jobRefs\":[\"job_0000000000000000000000000000000a\"]}"),
        };
        request.Headers.Add(Confirm, "true");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(fakes.Outbox.ControlCalls);
    }

    [Fact]
    public async Task An_undeclared_empty_body_is_still_an_absent_body()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        // The other side of the peek: a caller that declares nothing and sends nothing is the bare
        // post, and still means "act with defaults" rather than 415.
        var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/outbox/billing/requeue")
        {
            Content = TestDashboardHost.UndeclaredContent(""),
        };
        request.Headers.Add(Confirm, "true");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var call = Assert.Single(fakes.Outbox.ControlCalls);
        Assert.Null(call.JobRefs);
        Assert.Null(call.Reason);
    }

    [Fact]
    public async Task Non_json_body_is_415()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/outbox/billing/requeue")
        {
            Content = new StringContent("reason=fixed", Encoding.UTF8, "text/plain"),
        };
        request.Headers.Add(Confirm, "true");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    // A driver throws InvalidOperationException too, as for an exhausted pool: only the listing's own refusal is a 409.
    [Fact]
    public async Task A_fault_of_the_quarantine_list_is_a_server_error_that_keeps_its_text()
    {
        var fakes = new FakeOperations();
        fakes.Outbox.ListQuarantined = static (_, _) => throw new InvalidOperationException("the pool is exhausted");
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.GetAsync("/acta/api/v1/outbox/billing/quarantined", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain(
            "the pool is exhausted",
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken),
            StringComparison.Ordinal
        );
    }
}
