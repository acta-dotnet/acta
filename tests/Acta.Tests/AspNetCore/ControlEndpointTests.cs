using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.Tests.AspNetCore.Fakes;
using Acta.Tests.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// Control endpoint behavior over the in-process host: verb dispatch to <see cref="IJobs"/>,
/// outcome-to-status mapping, the confirmation every control passes, body validation, and the opt-in
/// default. The fake applies for FoundJobRef, reports not-found for MissingJobRef, and rejected
/// for RejectedJobRef.
/// </summary>
public sealed class ControlEndpointTests
{
    private const string Confirm = "X-Acta-Control";
    private const string NotConfirmed = "Control request not confirmed.";

    private static readonly string Found = FakeJobs.FoundJobRef.ToString();
    private static readonly string Missing = FakeJobs.MissingJobRef.ToString();
    private static readonly string Rejected = FakeJobs.RejectedJobRef.ToString();

    private static Task<(WebApplication App, HttpClient Client)> StartWithControlsAsync(
        FakeOperations? fakes = null,
        Action<ActaDashboardOptions>? configure = null
    ) =>
        TestDashboardHost.StartAsync(
            options =>
            {
                options.EnableControls = true;
                configure?.Invoke(options);
            },
            fakes: fakes
        );

    private static HttpRequestMessage Post(string path, string? reason = "because", bool confirm = true, string? rawBody = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Content = rawBody is not null
            ? new StringContent(rawBody, Encoding.UTF8, "application/json")
            : JsonContent.Create(new { reasonMessage = reason });
        return Confirmed(request, confirm);
    }

    // A confirmed request carries the header. An unconfirmed one carries none of the three ways a control is confirmed:
    // its JSON goes as text/plain, the body a page on another origin can post without a CORS preflight.
    private static HttpRequestMessage Confirmed(HttpRequestMessage request, bool confirm)
    {
        if (confirm)
        {
            request.Headers.Add(Confirm, "true");
        }
        else if (request.Content is { } content)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        }
        return request;
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("restart")]
    [InlineData("cancel")]
    public async Task Each_verb_dispatches_to_jobs_and_applies(string verb)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/{verb}"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("\"action\":\"applied\"", body);
        var call = Assert.Single(fakes.Jobs.ControlCalls);
        Assert.Equal((verb, FakeJobs.FoundJobRef, "because", (string?)null, (int?)null), call);
    }

    [Fact]
    public async Task Cancel_records_the_authenticated_principal_as_actor()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAuthenticatedAsync(
            "test-operator",
            options => options.EnableControls = true,
            fakes
        );
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/cancel"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(fakes.Jobs.ControlCalls);
        Assert.Equal("test-operator", call.Actor);
    }

    [Fact]
    public async Task Cancel_records_no_actor_for_a_named_principal_no_handler_authenticated()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(
            options => options.EnableControls = true,
            fakes: fakes,
            configureApp: app =>
                app.Use(
                    (ctx, next) =>
                    {
                        // An identity with no authentication type: it has a name and IsAuthenticated is false.
                        ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "from-a-header")]));
                        return next(ctx);
                    }
                )
        );
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/cancel"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Assert.Single(fakes.Jobs.ControlCalls).Actor);
    }

    [Fact]
    public async Task The_signal_and_input_routes_record_the_authenticated_principal_as_actor()
    {
        // These three read their own request, outside the helper every other control route shares.
        var fakes = JobWithInput(JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes("{\"a\":1}")));
        var (app, client) = await TestDashboardHost.StartAuthenticatedAsync(
            "test-operator",
            options => options.EnableControls = true,
            fakes
        );
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        var signal = $"/acta/api/v1/jobs/{Found}/signals/approval";

        var raised = await client.SendAsync(Confirmed(new HttpRequestMessage(HttpMethod.Post, signal), confirm: true), ct);
        var cleared = await client.SendAsync(Confirmed(new HttpRequestMessage(HttpMethod.Delete, signal), confirm: true), ct);
        var replaced = await client.SendAsync(UpdateInput(new { input = new { json = new { b = 2 } } }), ct);

        Assert.Equal(HttpStatusCode.OK, raised.StatusCode);
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal("test-operator", Assert.Single(fakes.Jobs.SignalCalls).Actor);
        Assert.Equal("test-operator", Assert.Single(fakes.Jobs.ClearSignalCalls).Actor);
        Assert.Equal("test-operator", Assert.Single(fakes.Jobs.InputUpdateActors));
    }

    /// <summary>A principal whose name holds a control character is the caller's 400 on these three, as on every other control.</summary>
    [Fact]
    public async Task The_signal_and_input_routes_refuse_a_principal_name_with_a_control_character()
    {
        var fakes = JobWithInput(JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes("{\"a\":1}")));
        var (app, client) = await TestDashboardHost.StartAuthenticatedAsync("al\u0001ice", options => options.EnableControls = true, fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        var signal = $"/acta/api/v1/jobs/{Found}/signals/approval";

        var raised = await client.SendAsync(Confirmed(new HttpRequestMessage(HttpMethod.Post, signal), confirm: true), ct);
        var cleared = await client.SendAsync(Confirmed(new HttpRequestMessage(HttpMethod.Delete, signal), confirm: true), ct);
        var replaced = await client.SendAsync(UpdateInput(new { input = new { json = new { b = 2 } } }), ct);
        var cancelled = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/cancel"), ct);

        Assert.All([raised, cleared, replaced, cancelled], response => Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode));
        Assert.Empty(fakes.Jobs.SignalCalls);
        Assert.Empty(fakes.Jobs.ClearSignalCalls);
        Assert.Empty(fakes.Jobs.InputUpdateActors);
    }

    [Fact]
    public async Task Rejected_maps_to_409_with_blocking_status()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Rejected}/pause"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("\"action\":\"rejected\"", body);
        Assert.Contains("\"status\":\"succeeded\"", body);
    }

    [Fact]
    public async Task A_rejected_restart_answers_409_with_the_blocking_status()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Rejected}/restart"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("\"action\":\"rejected\",\"status\":\"succeeded\"", body);
    }

    [Fact]
    public async Task Unknown_job_maps_to_404()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Missing}/cancel"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("\"action\":\"not-found\"", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Missing_confirmation_header_is_400_and_never_reaches_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause"),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(NotConfirmed, await TitleAsync(response));
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    // The confirmation runs before a route reads its key, so an unconfirmed call with a malformed one answers the confirmation.
    [Theory]
    [InlineData("/acta/api/v1/jobs/not-a-ref/pause")]
    [InlineData("/acta/api/v1/jobs/not-a-ref/signals/approval")]
    public async Task An_unconfirmed_call_is_refused_before_its_route_key_is_read(string path)
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, path), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(NotConfirmed, await TitleAsync(response));
    }

    [Theory]
    [InlineData("true", HttpStatusCode.OK)]
    [InlineData("True", HttpStatusCode.BadRequest)]
    [InlineData("false", HttpStatusCode.BadRequest)]
    [InlineData("1", HttpStatusCode.BadRequest)]
    public async Task The_confirmation_header_alone_passes_only_with_true(string value, HttpStatusCode expected)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause");
        request.Headers.Add(Confirm, value);
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, fakes.Jobs.ControlCalls.Count);
    }

    // A JSON content type is one no page on another origin can post without a preflight, so it confirms on its own.
    [Theory]
    [InlineData("application/json")]
    [InlineData("application/json; charset=utf-8")]
    [InlineData("application/merge-patch+json")]
    public async Task A_json_content_type_alone_confirms_a_control(string contentType)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause")
        {
            Content = new StringContent("""{"reasonMessage":"because"}"""),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("because", Assert.Single(fakes.Jobs.ControlCalls).Reason);
    }

    [Fact]
    public async Task A_json_body_in_a_charset_the_server_cannot_read_is_a_415()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause")
        {
            Content = new StringContent("""{"reasonMessage":"because"}"""),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; charset=bogus");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    // A browser attaches Basic and Negotiate credentials by itself, never a bearer token, so only Bearer confirms.
    [Theory]
    [InlineData("Bearer", HttpStatusCode.OK)]
    [InlineData("bearer", HttpStatusCode.OK)]
    [InlineData("Basic", HttpStatusCode.BadRequest)]
    [InlineData("Negotiate", HttpStatusCode.BadRequest)]
    public async Task Only_a_bearer_authorization_header_alone_confirms_a_control(string scheme, HttpStatusCode expected)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause");
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme, "x");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(expected == HttpStatusCode.OK ? 1 : 0, fakes.Jobs.ControlCalls.Count);
    }

    // The bodies a form on another origin can post. The confirmation refuses them before the body is read, so the answer
    // is its 400 and not the 415 the body reader gives a confirmed call.
    [Theory]
    [InlineData("application/x-www-form-urlencoded", "reasonMessage=because")]
    [InlineData("multipart/form-data; boundary=x", "--x\r\nContent-Disposition: form-data; name=\"reasonMessage\"\r\n\r\nbecause\r\n--x--")]
    [InlineData("text/plain", """{"reasonMessage":"because"}""")]
    public async Task A_cross_site_form_body_is_refused_before_it_is_read(string contentType, string body)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        HttpRequestMessage Form(bool confirm)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause") { Content = new StringContent(body) };
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            if (confirm)
            {
                request.Headers.Add(Confirm, "true");
            }
            return request;
        }

        var unconfirmed = await client.SendAsync(Form(confirm: false), ct);
        var confirmed = await client.SendAsync(Form(confirm: true), ct);

        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
        Assert.Equal(NotConfirmed, await TitleAsync(unconfirmed));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, confirmed.StatusCode);
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    [Fact]
    public async Task Confirmation_header_is_optional_when_disabled_in_options()
    {
        var (app, client) = await StartWithControlsAsync(configure: options => options.Advanced.RequireControlConfirmation = false);
        await using var _ = app;

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause"),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // The header's name is the host's to choose, the default name then confirms nothing, and the value is always true,
    // which is what the dashboard sends.
    [Theory]
    [InlineData("X-Ops-Confirm", "true", HttpStatusCode.OK)]
    [InlineData("X-Ops-Confirm", "yes", HttpStatusCode.BadRequest)]
    [InlineData(Confirm, "true", HttpStatusCode.BadRequest)]
    public async Task A_renamed_confirmation_header_still_carries_true(string header, string value, HttpStatusCode expected)
    {
        var (app, client) = await StartWithControlsAsync(configure: options =>
            options.Advanced.ControlConfirmationHeaderName = "X-Ops-Confirm"
        );
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause");
        request.Headers.Add(header, value);
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.BadRequest)
        {
            Assert.Contains("X-Ops-Confirm: true", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        }
    }

    /// <summary>
    /// Every control the API maps, whatever its method, answers the confirmation's 400 to a call with no body and no
    /// headers. The routes are read from the endpoint graph, so a control mapped outside the controls group fails here.
    /// </summary>
    [Fact]
    public async Task Every_control_route_refuses_an_unconfirmed_call()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        var controls = ControlRoutes(app);

        var wrong = new List<string>();
        foreach (var (method, path) in controls)
        {
            using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), ct);
            if (response.StatusCode != HttpStatusCode.BadRequest || await TitleAsync(response) != NotConfirmed)
            {
                wrong.Add($"{method} {path}: answered {(int)response.StatusCode}.");
            }
        }

        Assert.True(controls.Count > 30, $"only {controls.Count} control routes; the walk is broken.");
        Assert.Contains(controls, control => control.Method == "PUT");
        Assert.Contains(controls, control => control.Method == "DELETE");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>
    /// With controls off, every control a mount with controls maps is mapped too, and answers 403 before it reads anything,
    /// confirmation included, with a problem that names the option turning controls on. No call reaches a facade.
    /// </summary>
    [Fact]
    public async Task Every_control_route_answers_403_naming_EnableControls_while_controls_are_off()
    {
        var (withControls, _) = await StartWithControlsAsync();
        await using var __ = withControls;
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        var controls = ControlRoutes(withControls);

        var wrong = new List<string>();
        foreach (var (method, path) in controls)
        {
            using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path), ct);
            var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
            if (
                response.StatusCode != HttpStatusCode.Forbidden
                || problem?["title"]?.GetValue<string>() != ControlsDisabled
                || problem["detail"]?.GetValue<string>() != ControlsDisabledDetail("MapActa")
            )
            {
                wrong.Add($"{method} {path}: answered {(int)response.StatusCode} {problem?["title"]}.");
            }
        }

        Assert.True(controls.Count > 30, $"only {controls.Count} control routes; the walk is broken.");
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.Empty(fakes.Jobs.ControlCalls);
        Assert.Empty(fakes.Jobs.SignalCalls);
        Assert.Empty(fakes.Tenants.RegisterCalls);
        Assert.Empty(fakes.Tags.UpsertCalls);
    }

    // Every control route the app maps, whatever its method, with its route values filled in.
    private static List<(string Method, string Path)> ControlRoutes(WebApplication app) =>
        [
            .. ((IEndpointRouteBuilder)app)
                .DataSources.SelectMany(source => source.Endpoints)
                .OfType<RouteEndpoint>()
                .Where(endpoint =>
                    endpoint.Metadata.GetMetadata<ActaOperationAttribute>() is { } operation && operation.Permission != ActaPermissions.Read
                )
                .SelectMany(endpoint =>
                    (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Select(method =>
                        (
                            method,
                            endpoint.RoutePattern.Parameters.Aggregate(endpoint.RoutePattern.RawText!, (path, parameter) =>
                                path.Replace($"{{{parameter.Name}}}", OpenApiExamples.RouteValues[parameter.Name], StringComparison.Ordinal)
                            )
                        )
                    )
                ),
        ];

    private const string ControlsDisabled = "Controls disabled.";

    private static string ControlsDisabledDetail(string mapping) =>
        $"Controls are disabled on this host. Set EnableControls = true in the {mapping} options to enable controls.";

    private static async Task<string?> TitleAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))?["title"]?.GetValue<string>();

    [Fact]
    public async Task Controls_are_disabled_by_default_and_never_reach_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/pause"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(ControlsDisabled, await TitleAsync(response));
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("12345")]
    [InlineData("job_nope")]
    [InlineData("job_2n1t201rmv87aae5j4csam8000")]
    [InlineData("job_01a14f4e-954e-7bf6-8ac6-09f3fcad8e3d")]
    [InlineData("01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("JOB_01a14f4e954e7bf68ac609f3fcad8e3d")]
    [InlineData("job_01a14f4e954e7bf68ac609f3fcad8e3g")]
    public async Task Malformed_job_ref_is_400(string jobRef)
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{jobRef}/pause"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // A ref the API cannot parse is caller input, not a miss: 404 means an addressable ref that
        // names no row, which is what lets the 404 carry the family envelope.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("jobRef is not a valid job ref.", body);
    }

    /// <summary>
    /// The all-zero ref is well formed, so a control and each write that reads its own ref, a signal, an input edit, and
    /// a tag write, hand it to the operation, which finds no job on a real store (GetJobIdSpec); the fake answers it.
    /// </summary>
    [Theory]
    [InlineData("POST", "pause", """{"reasonMessage":"because"}""")]
    [InlineData("POST", "signals/approval", "{}")]
    [InlineData("PUT", "input", """{"input":{"json":{"invoiceId":1}},"reasonMessage":"because"}""")]
    [InlineData("PUT", "tags/env", """{"value":"prod"}""")]
    public async Task A_write_to_the_all_zero_job_ref_reaches_its_operation(string method, string route, string json)
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;
        var request = new HttpRequestMessage(new HttpMethod(method), $"/acta/api/v1/jobs/job_00000000000000000000000000000000/{route}")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        var response = await client.SendAsync(Confirmed(request, confirm: true), TestContext.Current.CancellationToken);

        // The fake decides the outcome; what matters is that the ref was neither refused nor thrown on.
        Assert.NotEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((int)response.StatusCode < 500, $"answered {response.StatusCode}");
    }

    [Theory]
    [InlineData("bad!/send-invoice/only")]
    [InlineData("billing/send%20invoice/only")]
    [InlineData("billing/send-invoice/bad!")]
    public async Task Malformed_schedule_segment_is_400(string schedule)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Post($"/acta/api/v1/schedules/{schedule}/trigger"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Schedules.TriggerCalls);
    }

    [Fact]
    public async Task Oversized_reason_is_400()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            Post($"/acta/api/v1/jobs/{Found}/pause", reason: new string('x', 600)),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    [Fact]
    public async Task Reason_is_trimmed_and_empty_becomes_null()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/pause", reason: "  spaced out  "), ct);
        await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/resume", reason: "   "), ct);

        Assert.Equal("spaced out", fakes.Jobs.ControlCalls[0].Reason);
        Assert.Null(fakes.Jobs.ControlCalls[1].Reason);
    }

    [Fact]
    public async Task Body_is_optional_and_non_json_bodies_are_rejected()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var bare = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause");
        bare.Headers.Add(Confirm, "true");
        var noBody = await client.SendAsync(bare, ct);

        var text = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause");
        text.Headers.Add(Confirm, "true");
        text.Content = new StringContent("reason=oops", Encoding.UTF8, "application/x-www-form-urlencoded");
        var formBody = await client.SendAsync(text, ct);

        var garbage = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/pause", rawBody: "{not json"), ct);

        Assert.Equal(HttpStatusCode.OK, noBody.StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, formBody.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, garbage.StatusCode);
        var call = Assert.Single(fakes.Jobs.ControlCalls);
        Assert.Null(call.Reason);
    }

    // Some generated clients write an omitted optional body as the JSON literal null; it acts exactly as no body does.
    [Fact]
    public async Task A_json_null_body_acts_as_no_body()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/pause", rawBody: "null"), ct);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))!;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("applied", body["action"]!.GetValue<string>());
        var call = Assert.Single(fakes.Jobs.ControlCalls);
        Assert.Equal(("pause", (string?)null, (int?)null), (call.Verb, call.Reason, call.ExpectedVersion));
    }

    [Fact]
    public async Task Undeclared_body_is_415_and_never_reaches_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        // Neither Content-Length nor Content-Type, but a real reasonMessage in the stream. Read as "no
        // body" the verb still applied and the operator's audit text vanished; the answer is the 415
        // this route already declares for a body it cannot parse.
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/pause")
        {
            Content = TestDashboardHost.UndeclaredContent("{\"reasonMessage\":\"draining the queue\"}"),
        };
        request.Headers.Add(Confirm, "true");

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Empty(fakes.Jobs.ControlCalls);
    }

    [Fact]
    public async Task A_declared_json_body_with_no_bytes_acts_as_no_body()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        // A generated client declares application/json on every call of an operation that takes a body, also when it
        // sends none; the bytes decide, so the control acts with its defaults.
        var response = await client.SendAsync(Post($"/acta/api/v1/jobs/{Found}/pause", rawBody: ""), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Assert.Single(fakes.Jobs.ControlCalls).Reason);
    }

    private static HttpRequestMessage PostReschedule(
        DateTime? nextRunAtUtc,
        string? reason = "because",
        bool confirm = true,
        string? rawBody = null
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/reschedule");
        request.Content = rawBody is not null
            ? new StringContent(rawBody, Encoding.UTF8, "application/json")
            : JsonContent.Create(new { nextRunAtUtc, reasonMessage = reason });
        return Confirmed(request, confirm);
    }

    [Fact]
    public async Task Reschedule_applies_and_captures_the_requested_instant()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var nextRunAtUtc = new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc);

        var response = await client.SendAsync(PostReschedule(nextRunAtUtc), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"action\":\"applied\"", body);
        var call = Assert.Single(fakes.Jobs.RescheduleCalls);
        Assert.Equal((FakeJobs.FoundJobRef, (DateTime?)nextRunAtUtc, "because", (string?)null, (int?)null), call);
    }

    [Fact]
    public async Task Reschedule_without_an_instant_runs_now()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostReschedule(null, rawBody: """{"reasonMessage":"because"}"""),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(fakes.Jobs.RescheduleCalls);
        Assert.Equal((FakeJobs.FoundJobRef, (DateTime?)null, "because", (string?)null, (int?)null), call);
    }

    [Fact]
    public async Task Reschedule_default_next_run_instant_is_400()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostReschedule(DateTime.MinValue), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.RescheduleCalls);
    }

    [Fact]
    public async Task Reschedule_oversized_reason_is_400()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostReschedule(new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc), reason: new string('x', 600)),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.RescheduleCalls);
    }

    [Fact]
    public async Task Reschedule_missing_confirmation_header_is_400_and_never_reaches_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostReschedule(new DateTime(2026, 8, 1, 12, 0, 0, DateTimeKind.Utc), confirm: false),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.RescheduleCalls);
    }

    private static HttpRequestMessage PostReprioritize(
        object? priority,
        string? reason = "because",
        bool confirm = true,
        string? rawBody = null
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/jobs/{Found}/reprioritize");
        request.Content = rawBody is not null
            ? new StringContent(rawBody, Encoding.UTF8, "application/json")
            : JsonContent.Create(new { priority, reasonMessage = reason });
        return Confirmed(request, confirm);
    }

    [Fact]
    public async Task Reprioritize_applies_and_captures_the_requested_priority()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostReprioritize("high"), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"action\":\"applied\"", body);
        var call = Assert.Single(fakes.Jobs.ReprioritizeCalls);
        Assert.Equal((FakeJobs.FoundJobRef, JobPriority.High, "because", (string?)null, (int?)null), call);
    }

    [Fact]
    public async Task Reprioritize_unknown_priority_name_is_400()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostReprioritize("nope"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.ReprioritizeCalls);
    }

    [Fact]
    public async Task Reprioritize_oversized_reason_is_400()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostReprioritize("high", reason: new string('x', 600)),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.ReprioritizeCalls);
    }

    [Fact]
    public async Task Reprioritize_missing_confirmation_header_is_400_and_never_reaches_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostReprioritize("high", confirm: false), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.ReprioritizeCalls);
    }

    private static HttpRequestMessage PostTrigger(
        string scheduleName = "only",
        string? reason = "because",
        bool confirm = true,
        string? rawBody = null
    )
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/schedules/billing/send-invoice/{scheduleName}/trigger");
        request.Content = rawBody is not null
            ? new StringContent(rawBody, Encoding.UTF8, "application/json")
            : JsonContent.Create(new { reasonMessage = reason });
        return Confirmed(request, confirm);
    }

    [Fact]
    public async Task Trigger_applies_and_captures_the_request()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostTrigger(), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"action\":\"applied\"", body);
        Assert.Contains($"\"jobRef\":\"{FakeSchedules.SlotJobRef}\"", body);
        var call = Assert.Single(fakes.Schedules.TriggerCalls);
        Assert.Equal(("only", "because", (string?)null), call);
    }

    [Fact]
    public async Task Trigger_unknown_schedule_is_404()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostTrigger(scheduleName: "missing"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("\"jobRef\":null", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(fakes.Schedules.TriggerCalls);
    }

    [Fact]
    public async Task Trigger_rejected_target_is_409()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostTrigger(scheduleName: "rejected"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(fakes.Schedules.TriggerCalls);
    }

    [Fact]
    public async Task Trigger_missing_confirmation_header_is_400_and_never_reaches_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostTrigger(confirm: false), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Schedules.TriggerCalls);
    }

    [Fact]
    public async Task Batch_endpoint_is_mapped_and_requires_jobs_when_controls_are_enabled()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(Post("/acta/api/v1/jobs/batch"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static HttpRequestMessage UpdateInput(object body, bool confirm = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/acta/api/v1/jobs/{Found}/input") { Content = JsonContent.Create(body) };
        return Confirmed(request, confirm);
    }

    private static FakeOperations JobWithInput(JobPayload? stored) => new() { Jobs = { StoredInput = stored } };

    [Fact]
    public async Task Update_binary_job_with_base64_preserves_the_custom_format_id()
    {
        var fakes = JobWithInput(JobPayload.FromBytes(JobPayloadFormat.Custom(200, "proto"), [9]));
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var bytes = new byte[] { 1, 2, 3, 4 };
        var response = await client.SendAsync(
            UpdateInput(new { input = new { base64 = Convert.ToBase64String(bytes), formatId = 200 } }),
            ct
        );
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var updated = Assert.Single(fakes.Jobs.InputUpdateCalls);
        Assert.Equal(200, updated.Format.Id);
        Assert.Equal(bytes, updated.Data.ToArray());

        var read = await client.GetAsync($"/acta/api/v1/jobs/{Found}/input", ct);
        Assert.Equal("200", Assert.Single(read.Headers.GetValues("X-Acta-Payload-Format")));
        Assert.Equal(bytes, await read.Content.ReadAsByteArrayAsync(ct));
    }

    [Fact]
    public async Task Update_json_job_with_input_still_applies_as_json()
    {
        var fakes = JobWithInput(JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes("{\"a\":1}")));
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var response = await client.SendAsync(UpdateInput(new { input = new { json = new { b = 2 } } }), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JobPayloadFormat.Json.Id, Assert.Single(fakes.Jobs.InputUpdateCalls).Format.Id);

        var read = await client.GetAsync($"/acta/api/v1/jobs/{Found}/input", ct);
        Assert.Equal("application/octet-stream", read.Content.Headers.ContentType?.MediaType);
        Assert.Equal("1", Assert.Single(read.Headers.GetValues("X-Acta-Payload-Format")));
    }

    [Fact]
    public async Task Update_binary_job_with_input_falls_back_to_json()
    {
        var fakes = JobWithInput(JobPayload.Bytes([1, 2]));

        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var response = await client.SendAsync(UpdateInput(new { input = new { json = new { b = 2 } } }), ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JobPayloadFormat.Json.Id, Assert.Single(fakes.Jobs.InputUpdateCalls).Format.Id);

        var read = await client.GetAsync($"/acta/api/v1/jobs/{Found}/input", ct);
        Assert.Equal("application/octet-stream", read.Content.Headers.ContentType?.MediaType);
        Assert.Equal("1", Assert.Single(read.Headers.GetValues("X-Acta-Payload-Format")));
    }

    [Fact]
    public async Task Update_with_two_body_fields_is_400()
    {
        var fakes = JobWithInput(JobPayload.FromBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes("{}")));
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            UpdateInput(
                new
                {
                    input = new
                    {
                        json = new { a = 1 },
                        base64 = "AQ==",
                        formatId = 2,
                    },
                }
            ),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.InputUpdateCalls);
    }

    [Fact]
    public async Task Update_invalid_base64_is_400()
    {
        var fakes = JobWithInput(JobPayload.FromBytes(JobPayloadFormat.Bytes, [1]));
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            UpdateInput(new { input = new { base64 = "not valid base64!", formatId = 2 } }),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.InputUpdateCalls);
    }

    [Fact]
    public async Task Update_no_input_job_is_409_with_the_status_and_version_the_verb_answers()
    {
        var fakes = JobWithInput(null);
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var response = await client.SendAsync(UpdateInput(new { input = new { json = new { a = 1 } } }), ct);
        var body = await response.Content.ReadAsStringAsync(ct);

        // The verb refuses a job with no input, so HTTP answers what IJobs answers rather than a refusal of its own.
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("\"action\":\"rejected\",\"status\":\"ready\"", body);
        Assert.Contains($"\"version\":{FakeJobs.CurrentJobVersion}", body);
        Assert.Single(fakes.Jobs.InputUpdateCalls);
    }

    private static HttpRequestMessage PostEnqueue(object body, bool confirm = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/jobs") { Content = JsonContent.Create(body) };
        return Confirmed(request, confirm);
    }

    /// <summary>
    /// 201 is a claim that this request created the row, and Location is the one thing a client reads
    /// a 201 for. A deduplicated enqueue created nothing, so it answers 200 with the ref it matched.
    /// </summary>
    [Fact]
    public async Task Enqueue_answers_201_with_Location_on_insert_and_200_on_a_dedup_match()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;
        object body = new
        {
            jobNamespace = "billing",
            jobName = "send-invoice",
            idempotencyKey = "invoice-9",
        };

        var created = await client.SendAsync(PostEnqueue(body), ct);
        var matched = await client.SendAsync(PostEnqueue(body), ct);

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var jobRef = JsonElement.Parse(await created.Content.ReadAsStringAsync(ct)).GetProperty("jobRef").GetString();
        Assert.Equal($"/acta/api/v1/jobs/{jobRef}", created.Headers.Location?.ToString());

        Assert.Equal(HttpStatusCode.OK, matched.StatusCode);
        var second = JsonElement.Parse(await matched.Content.ReadAsStringAsync(ct));
        Assert.Equal(jobRef, second.GetProperty("jobRef").GetString());
        Assert.Equal("deduplicated", second.GetProperty("action").GetString());
    }

    [Fact]
    public async Task Enqueue_with_base64_and_format_id_creates_and_reads_back_as_bytes()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var bytes = new byte[] { 5, 6, 7 };
        var response = await client.SendAsync(
            PostEnqueue(
                new
                {
                    jobNamespace = "billing",
                    jobName = "send-invoice",
                    input = new { base64 = Convert.ToBase64String(bytes), formatId = 2 },
                }
            ),
            ct
        );
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var enqueued = Assert.Single(fakes.Jobs.EnqueueRequests);
        Assert.Equal(JobPayloadFormat.Bytes.Id, enqueued.Input.Format.Id);
        Assert.Equal(bytes, enqueued.Input.Data.ToArray());

        var jobRef = JsonElement.Parse(await response.Content.ReadAsStringAsync(ct)).GetProperty("jobRef").GetString();
        var read = await client.GetAsync($"/acta/api/v1/jobs/{jobRef}/input", ct);
        Assert.Equal("2", Assert.Single(read.Headers.GetValues("X-Acta-Payload-Format")));
        Assert.Equal(bytes, await read.Content.ReadAsByteArrayAsync(ct));
    }

    [Fact]
    public async Task Enqueue_base64_without_format_id_is_400()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostEnqueue(
                new
                {
                    jobNamespace = "billing",
                    jobName = "send-invoice",
                    input = new { base64 = Convert.ToBase64String(new byte[] { 1 }) },
                }
            ),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.EnqueueRequests);
    }

    [Fact]
    public async Task Enqueue_format_id_without_a_body_is_400()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostEnqueue(
                new
                {
                    jobNamespace = "billing",
                    jobName = "send-invoice",
                    input = new { formatId = 2 },
                }
            ),
            TestContext.Current.CancellationToken
        );
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Jobs.EnqueueRequests);
    }

    /// <summary>
    /// The lane, concurrency key, and tags reach the engine as the body carries them, where the same
    /// normalization the .NET request goes through applies; an absent member stays absent, so the
    /// definition's lane and an unconstrained key apply as before.
    /// </summary>
    [Fact]
    public async Task Enqueue_forwards_lane_concurrency_key_and_tags_and_leaves_absent_ones_null()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var full = await client.SendAsync(
            PostEnqueue(
                new
                {
                    jobNamespace = "billing",
                    jobName = "send-invoice",
                    lane = "reports",
                    concurrencyKey = "customer:42",
                    tags = new object[] { new { name = "source", value = "dashboard" }, new { name = "review-needed" } },
                }
            ),
            ct
        );
        var bare = await client.SendAsync(PostEnqueue(new { jobNamespace = "billing", jobName = "send-invoice" }), ct);

        Assert.Equal(HttpStatusCode.Created, full.StatusCode);
        Assert.Equal(HttpStatusCode.Created, bare.StatusCode);
        var (withMetadata, without) = (fakes.Jobs.EnqueueRequests[0], fakes.Jobs.EnqueueRequests[1]);
        Assert.Equal("reports", withMetadata.Lane);
        Assert.Equal("customer:42", withMetadata.ConcurrencyKey);
        Assert.Equal([new TagInput("source", "dashboard"), new TagInput("review-needed")], withMetadata.Tags);
        Assert.Null(without.Lane);
        Assert.Null(without.ConcurrencyKey);
        Assert.Null(without.Tags);
    }

    private static HttpRequestMessage PostTenant(object body, bool confirm = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/tenants") { Content = JsonContent.Create(body) };
        return Confirmed(request, confirm);
    }

    [Fact]
    public async Task Register_tenant_applies_and_returns_the_canonical_key()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostTenant(
                new
                {
                    tenantName = "Cust-001 ",
                    displayName = "Acme Corp",
                    description = "Acme",
                }
            ),
            TestContext.Current.CancellationToken
        );
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.DoesNotContain("\"tenantId\"", body);
        Assert.Contains("\"tenantName\":\"cust-001\"", body);
        var call = Assert.Single(fakes.Tenants.RegisterCalls);
        Assert.Equal(("cust-001", "Acme Corp", "Acme"), call);
    }

    [Fact]
    public async Task Tenant_register_requires_a_key()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostTenant(new { description = "no key" }), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Tenants.RegisterCalls);
    }

    [Fact]
    public async Task Tenant_register_maps_an_invalid_key_to_400()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.SendAsync(PostTenant(new { tenantName = "bad key" }), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Tenant_register_without_confirmation_is_400_and_never_reaches_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            PostTenant(new { tenantName = "cust-001" }, confirm: false),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Tenants.RegisterCalls);
    }

    [Fact]
    public async Task Tenant_register_is_disabled_by_default_and_never_reaches_jobs()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
        await using var _ = app;

        var response = await client.SendAsync(PostTenant(new { tenantName = "cust-001" }), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(ControlsDisabled, await TitleAsync(response));
        Assert.Empty(fakes.Tenants.RegisterCalls);
    }

    [Fact]
    public async Task Standalone_api_mapping_opts_into_controls_and_defaults_off()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        var fakes = new FakeOperations();
        builder.Services.AddSingleton<IJobs>(fakes.Jobs);
        var app = builder.Build();
        app.MapActaApi("/ops/api", options => options.EnableControls = true);
        app.MapActaApi("/ops/readonly");
        await app.StartAsync(TestContext.Current.CancellationToken);
        await using var _ = app;
        var client = app.GetTestClient();
        var ct = TestContext.Current.CancellationToken;

        var enabled = await client.SendAsync(Post($"/ops/api/v1/jobs/{Found}/pause"), ct);
        var disabled = await client.SendAsync(Post($"/ops/readonly/v1/jobs/{Found}/pause"), ct);

        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
        Assert.Equal(
            ControlsDisabledDetail("MapActaApi"),
            JsonNode.Parse(await disabled.Content.ReadAsStringAsync(ct))?["detail"]?.GetValue<string>()
        );
    }

    [Fact]
    public async Task Definition_overrides_out_of_range_value_is_400()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Put, "/acta/api/v1/definitions/billing/send-invoice/overrides")
        {
            Content = JsonContent.Create(new { expectedVersion = 1, overrides = new DefinitionPolicyOverrides(MaxAttempts: 0) }),
        };
        request.Headers.Add(Confirm, "true");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("send-invoice", 1, HttpStatusCode.OK, "applied")]
    [InlineData("send-invoice", 999, HttpStatusCode.Conflict, "version-conflict")]
    [InlineData("missing", 1, HttpStatusCode.NotFound, "not-found")]
    public async Task Definition_retire_maps_the_verb_outcome(string jobName, int expectedVersion, HttpStatusCode status, string action)
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/definitions/billing/{jobName}/retire")
        {
            Content = JsonContent.Create(new { expectedVersion, reasonMessage = "handler dropped" }),
        };
        request.Headers.Add(Confirm, "true");
        var response = await client.SendAsync(request, ct);

        Assert.Equal(status, response.StatusCode);
        Assert.Contains($"\"action\":\"{action}\"", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("acknowledge")]
    [InlineData("resolve")]
    public async Task Alert_verb_dispatches_and_applies(string verb)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var alertRef = AlertRef.New();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/alerts/{alertRef}/" + verb)
        {
            Content = JsonContent.Create(new { reasonMessage = "because" }),
        };
        request.Headers.Add(Confirm, "true");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"action\":\"applied\"", body);
        Assert.Contains($"\"alertRef\":\"{alertRef}\"", body);
        var calls = verb == "acknowledge" ? fakes.Alerts.AcknowledgeCalls : fakes.Alerts.ResolveCalls;
        var call = Assert.Single(calls);
        Assert.Equal((alertRef, "because", (string?)null), call);
    }

    [Theory]
    [InlineData("acknowledge")]
    [InlineData("resolve")]
    public async Task Alert_verb_unknown_alert_is_404(string verb)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/alerts/{default(AlertRef)}/" + verb);
        request.Headers.Add(Confirm, "true");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(fakes.Alerts.AcknowledgeCalls);
        Assert.Empty(fakes.Alerts.ResolveCalls);
    }

    [Theory]
    [InlineData("acknowledge")]
    [InlineData("resolve")]
    public async Task Alert_verb_with_no_body_is_a_presence_only_request(string verb)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var alertRef = AlertRef.New();
        var request = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/alerts/{alertRef}/" + verb);
        request.Headers.Add(Confirm, "true");
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var calls = verb == "acknowledge" ? fakes.Alerts.AcknowledgeCalls : fakes.Alerts.ResolveCalls;
        var call = Assert.Single(calls);
        Assert.Equal((alertRef, (string?)null, (string?)null), call);
    }

    [Fact]
    public async Task Input_template_answers_the_type_its_format_name_and_the_skeleton()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.GetAsync(
            "/acta/api/v1/definitions/billing/send-invoice/input-template",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"inputTypeName\":\"Billing.SendInvoice\"", body);
        Assert.Contains("\"inputFormatName\":\"json\"", body);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("""{"invoiceId":0,"note":null}""", json.RootElement.GetProperty("templateJson").GetString());
        Assert.DoesNotContain(json.RootElement.EnumerateObject(), property => property.Name == "inputFormat");
    }

    // A dashboard can point at a ledger whose job assemblies it never loaded; the form reads the 404 as no
    // template and keeps an empty editor.
    [Fact]
    public async Task Input_template_for_a_job_this_host_does_not_know_is_404()
    {
        var (app, client) = await StartWithControlsAsync();
        await using var _ = app;

        var response = await client.GetAsync(
            "/acta/api/v1/definitions/billing/unknown/input-template",
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("acknowledge")]
    [InlineData("resolve")]
    public async Task Alert_verb_missing_confirmation_header_is_400_and_never_reaches_jobs(string verb)
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/alerts/{AlertRef.New()}/" + verb),
            TestContext.Current.CancellationToken
        );

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(fakes.Alerts.AcknowledgeCalls);
        Assert.Empty(fakes.Alerts.ResolveCalls);
    }
}
