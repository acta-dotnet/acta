using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Acta.AspNetCore;
using Acta.Testing;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// HTTP endpoints for runtime dynamic schedules: <c>PUT /schedules/{ns}/{job}/{name}</c>,
/// <c>DELETE /schedules/{ns}/{job}/{name}</c>, and <c>GET /schedules?origin=...&amp;tenantName=...</c>,
/// including status mapping (201/200/400/403/404/409), confirmation/permission enforcement, and real SQLite
/// round-trips.
/// </summary>
public sealed class DynamicScheduleEndpointsTests
{
    private const string Prefix = "/acta/api/v1/schedules";
    private const string Confirm = "X-Acta-Control";

    private static Task<(WebApplication App, HttpClient Client)> StartWithControlsAsync(FakeOperations fakes) =>
        TestDashboardHost.StartAuthenticatedAsync("ops-lead", options => options.EnableControls = true, fakes);

    private static HttpRequestMessage Put(string path, string json, bool confirm = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, Prefix + path)
        {
            Content = new StringContent(json, Encoding.UTF8, confirm ? "application/json" : "text/plain"),
        };
        if (confirm)
        {
            request.Headers.Add(Confirm, "true");
        }
        return request;
    }

    private static HttpRequestMessage Delete(string path, bool confirm = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, Prefix + path);
        if (confirm)
        {
            request.Headers.Add(Confirm, "true");
        }
        return request;
    }

    [Fact]
    public async Task Put_creates_with_201_Location_and_updates_with_200_Location()
    {
        var fakes = new FakeOperations();
        UpsertScheduleRequest? captured = null;
        string? capturedActor = null;
        var inner = fakes.Schedules.Upsert;
        fakes.Schedules.Upsert = (schedule, req, actor, ct) =>
        {
            captured = req;
            capturedActor = actor;
            return inner(schedule, req, actor, ct);
        };

        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var body = """
            {
              "expression": "0 9 * * *",
              "timeZoneId": "Europe/Ljubljana",
              "misfireStrategy": "catch-up-all",
              "maxOutstanding": 3,
              "fullBehavior": "skip",
              "expireAfterSeconds": 600,
              "expireAction": "continue",
              "availability": "office-hours",
              "startAtUtc": "2027-01-01T00:00:00Z",
              "endBeforeUtc": "2028-01-01T00:00:00Z",
              "description": "Morning customer digest",
              "tenantName": "acme",
              "input": { "json": { "tag": "vip" } },
              "reasonMessage": "  Onboarded acme.  "
            }
            """;

        var first = await client.SendAsync(Put("/billing/send-digest/acme-morning", body), ct);
        var firstJson = await first.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal($"{Prefix}/billing/send-digest/acme-morning", first.Headers.Location?.ToString());
        Assert.Contains("\"created\":true", firstJson, StringComparison.Ordinal);
        Assert.Equal("ops-lead", capturedActor);
        Assert.NotNull(captured);
        Assert.Equal("0 9 * * *", captured.Expression);
        Assert.Equal("Europe/Ljubljana", captured.TimeZoneId);
        Assert.Equal(MisfireStrategy.CatchUpAll, captured.MisfireStrategy);
        Assert.Equal(3, captured.MaxOutstanding);
        Assert.Equal(ScheduleFullBehavior.Skip, captured.FullBehavior);
        Assert.Equal(TimeSpan.FromSeconds(600), captured.ExpireAfter);
        Assert.Equal(ScheduleExpireAction.Continue, captured.ExpireAction);
        Assert.Equal("office-hours", captured.Availability);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), captured.StartAtUtc);
        Assert.Equal(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero), captured.EndBeforeUtc);
        Assert.Equal("Morning customer digest", captured.Description);
        Assert.Equal("acme", captured.TenantName);
        Assert.Equal("Onboarded acme.", captured.ReasonMessage);
        Assert.NotNull(captured.Input);
        Assert.Equal(JobPayloadFormat.Json.Id, captured.Input.Value.Format.Id);

        var second = await client.SendAsync(Put("/billing/send-digest/acme-morning", body), ct);
        var secondJson = await second.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal($"{Prefix}/billing/send-digest/acme-morning", second.Headers.Location?.ToString());
        Assert.Contains("\"created\":false", secondJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Put_without_a_misfire_strategy_takes_the_default_a_declaration_has()
    {
        var fakes = new FakeOperations();
        UpsertScheduleRequest? captured = null;
        var inner = fakes.Schedules.Upsert;
        fakes.Schedules.Upsert = (schedule, req, actor, ct) =>
        {
            captured = req;
            return inner(schedule, req, actor, ct);
        };

        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var response = await client.SendAsync(Put("/billing/send-digest/acme-morning", """{ "expression": "0 9 * * *" }"""), ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new ScheduleAttribute("nightly", "PT5M").MisfireStrategy, captured!.MisfireStrategy);
    }

    [Fact]
    public async Task Put_maps_missing_rejected_validation_and_malformed_input_cleanly()
    {
        var fakes = new FakeOperations();
        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var missing = await client.SendAsync(Put("/billing/send-digest/missing", """{"expression":"5m"}"""), ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var rejected = await client.SendAsync(Put("/billing/send-digest/rejected", """{"expression":"5m"}"""), ct);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("declared in code", await rejected.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);

        // Malformed payload envelope (both json and base64) -> 400.
        var badInput = await client.SendAsync(
            Put("/billing/send-digest/acme", """{"expression":"5m","input":{"json":{"a":1},"base64":"AA==","formatId":2}}"""),
            ct
        );
        Assert.Equal(HttpStatusCode.BadRequest, badInput.StatusCode);

        // Unknown field rejected by UnmappedMemberHandling.Disallow -> 400.
        var unknownField = await client.SendAsync(Put("/billing/send-digest/acme", """{"expression":"5m","bogusField":1}"""), ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknownField.StatusCode);

        // ArgumentException from handler -> 400.
        fakes.Schedules.Upsert = (_, _, _, _) => throw new ArgumentException("bad cron expression");
        var invalid = await client.SendAsync(Put("/billing/send-digest/acme", """{"expression":"bad"}"""), ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("bad cron expression", await invalid.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delete_removes_dynamic_rejects_declared_and_passes_trimmed_reason()
    {
        var fakes = new FakeOperations();
        string? seenReason = null;
        string? seenActor = null;
        var inner = fakes.Schedules.Remove;
        fakes.Schedules.Remove = (schedule, reason, actor, ct) =>
        {
            seenReason = reason;
            seenActor = actor;
            return inner(schedule, reason, actor, ct);
        };

        var (app, client) = await StartWithControlsAsync(fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var ok = await client.SendAsync(Delete("/billing/send-digest/acme?reasonMessage=%20Cancelled%20plan.%20"), ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("Cancelled plan.", seenReason);
        Assert.Equal("ops-lead", seenActor);

        var declared = await client.SendAsync(Delete("/billing/send-digest/rejected"), ct);
        Assert.Equal(HttpStatusCode.Conflict, declared.StatusCode);

        var missing = await client.SendAsync(Delete("/billing/send-digest/missing"), ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        // Missing X-Acta-Control confirmation on DELETE -> 400.
        var unconfirmed = await client.SendAsync(Delete("/billing/send-digest/acme", confirm: false), ct);
        Assert.Equal(HttpStatusCode.BadRequest, unconfirmed.StatusCode);
    }

    [Fact]
    public async Task List_binds_origin_and_tenantName_filters_and_rejects_unknown_origin()
    {
        var fakes = new FakeOperations();
        ListSchedulesQuery? captured = null;
        fakes.Schedules.List = (query, _) =>
        {
            captured = query;
            return Task.FromResult(new ListSchedulesResponse([], null, false, 50, null));
        };

        var (app, client) = await TestDashboardHost.StartAsync(fakes: fakes);
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var response = await client.GetAsync($"{Prefix}?origin=dynamic&tenantName=acme", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(captured);
        Assert.Equal(ScheduleOrigin.Dynamic, captured.Origin);
        Assert.Equal("acme", captured.TenantName);

        var invalid = await client.GetAsync($"{Prefix}?origin=unknown", ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var unspecified = await client.GetAsync($"{Prefix}?origin=unspecified", ct);
        Assert.Equal(HttpStatusCode.BadRequest, unspecified.StatusCode);
    }

    [Fact]
    public async Task Upsert_and_remove_enforce_control_permission()
    {
        var fakes = new FakeOperations();
        var (app, client) = await TestDashboardHost.StartAsync(
            configureDashboard: options =>
            {
                options.EnableControls = true;
                options.RequirePermissions = true;
            },
            configureBuilder: builder =>
            {
                builder.Services.AddAuthorization(auth =>
                {
                    auth.AddPolicy(ActaPermissions.Read, p => p.RequireAuthenticatedUser());
                    auth.AddPolicy(ActaPermissions.Enqueue, p => p.RequireClaim("perm", ActaPermissions.Enqueue));
                    auth.AddPolicy(ActaPermissions.Control, p => p.RequireClaim("perm", ActaPermissions.Control));
                    auth.AddPolicy(ActaPermissions.Admin, p => p.RequireClaim("perm", ActaPermissions.Admin));
                });
            },
            fakes: fakes,
            configureApp: a =>
            {
                a.Use(
                    (ctx, next) =>
                    {
                        ctx.User = new System.Security.Claims.ClaimsPrincipal(
                            new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("name", "reader-only")], "Test")
                        );
                        return next(ctx);
                    }
                );
                a.UseAuthorization();
            }
        );
        await using var _ = app;
        var ct = TestContext.Current.CancellationToken;

        var putRes = await client.SendAsync(Put("/billing/send-digest/acme", """{"expression":"5m"}"""), ct);
        Assert.Equal(HttpStatusCode.Forbidden, putRes.StatusCode);

        var delRes = await client.SendAsync(Delete("/billing/send-digest/acme"), ct);
        Assert.Equal(HttpStatusCode.Forbidden, delRes.StatusCode);
    }

    [Fact]
    public async Task Real_sqlite_end_to_end_upsert_list_get_and_remove_round_trip()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(Path.GetTempPath(), $"acta-http-dyn-{Guid.NewGuid():N}.db");
        const string ns = "http-dyn";
        try
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
            await using var testHost = await ActaTestHost.StartAsync(
                (j, _) =>
                {
                    j.UseSqlite(o =>
                    {
                        o.ConnectionString = connectionString;
                        o.MigrateOnStartup = true;
                    });
                    j.OverrideNamespace<TestJobsManifest>(ns);
                    j.AddWorker<TestJobsManifest>(w => w.OwnerTeam = "test");
                },
                new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
                ct
            );

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(testHost.Jobs);
            var app = builder.Build();
            app.MapActaApi("/acta/api", o =>
            {
                o.LocalOnly = false;
                o.Advanced.UnsafeAllowAnonymousRemoteAccess = true;
                o.EnableControls = true;
            });
            await app.StartAsync(ct);
            await using var _ = app;
            var client = app.GetTestClient();

            await testHost.Jobs.Tenants.RegisterAsync("acme", ct: ct);

            // 1. Create a PerOccurrence dynamic schedule with tenant + JSON input -> 201 Created.
            var createBody = """
                {
                  "expression": "0 8 * * *",
                  "timeZoneId": "UTC",
                  "tenantName": "acme",
                  "input": { "json": { "tag": "from-http" } },
                  "description": "Acme daily run",
                  "reasonMessage": "Created via HTTP"
                }
                """;
            var created = await client.SendAsync(Put($"/{ns}/code-schedule-per-occurrence/acme-daily", createBody), ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal($"{Prefix}/{ns}/code-schedule-per-occurrence/acme-daily", created.Headers.Location?.ToString());

            // 2. GET detail reflects origin=dynamic, tenantName=acme, inputText.
            var detail = await client.GetAsync($"{Prefix}/{ns}/code-schedule-per-occurrence/acme-daily", ct);
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            using (var doc = JsonDocument.Parse(await detail.Content.ReadAsStringAsync(ct)))
            {
                Assert.Equal("dynamic", doc.RootElement.GetProperty("origin").GetString());
                Assert.Equal("acme", doc.RootElement.GetProperty("tenantName").GetString());
                Assert.Equal("json", doc.RootElement.GetProperty("inputFormat").GetString());
                Assert.Contains("from-http", doc.RootElement.GetProperty("inputText").GetString(), StringComparison.Ordinal);
            }

            // 3. List filtered by origin=dynamic&tenantName=acme returns the schedule.
            var list = await client.GetAsync($"{Prefix}?jobNamespace={ns}&origin=dynamic&tenantName=acme", ct);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            using (var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync(ct)))
            {
                var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
                Assert.Equal("acme-daily", item.GetProperty("scheduleName").GetString());
                Assert.Equal("dynamic", item.GetProperty("origin").GetString());
                Assert.True(item.GetProperty("hasInput").GetBoolean());
            }

            // 4. Attempting to PUT or DELETE a code-declared schedule returns 409 Conflict.
            var overwriteDeclared = await client.SendAsync(Put($"/{ns}/code-schedule-mixed/from-attr", """{"expression":"5m"}"""), ct);
            Assert.Equal(HttpStatusCode.Conflict, overwriteDeclared.StatusCode);
            var deleteDeclared = await client.SendAsync(Delete($"/{ns}/code-schedule-mixed/from-attr"), ct);
            Assert.Equal(HttpStatusCode.Conflict, deleteDeclared.StatusCode);

            // 5. Unpublished calendar returns 409 Conflict with Reason.
            var missingCal = await client.SendAsync(
                Put($"/{ns}/code-schedule-per-occurrence/cal-sched", """{"calendar":"no-such-cal","input":{"json":{"tag":"x"}}}"""),
                ct
            );
            Assert.Equal(HttpStatusCode.Conflict, missingCal.StatusCode);

            // 6. Update existing dynamic schedule -> 200 OK.
            var updated = await client.SendAsync(
                Put($"/{ns}/code-schedule-per-occurrence/acme-daily", createBody.Replace("0 8 * * *", "0 9 * * *")),
                ct
            );
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

            // 7. DELETE removes it -> 200 OK, subsequent GET -> 404 NotFound.
            var removed = await client.SendAsync(Delete($"/{ns}/code-schedule-per-occurrence/acme-daily?reasonMessage=Done+testing"), ct);
            Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
            var after = await client.GetAsync($"{Prefix}/{ns}/code-schedule-per-occurrence/acme-daily", ct);
            Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }
}
