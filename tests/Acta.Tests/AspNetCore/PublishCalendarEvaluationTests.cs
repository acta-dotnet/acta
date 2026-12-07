using System.Net;
using System.Net.Http.Json;
using Acta.AspNetCore;
using Acta.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// Verifies that <c>POST /v1/calendars/{ns}/{name}/publish</c> answers <c>422 Unprocessable Entity</c>
/// (matching <c>previewCalendar</c>) when a candidate availability calendar never intersects a bound schedule's
/// fire times instead of letting <see cref="InvalidOperationException"/> surface as 500.
/// </summary>
public sealed class PublishCalendarEvaluationTests
{
    [Fact]
    public async Task Publish_returns_422_when_candidate_availability_never_intersects_bound_schedule()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(Path.GetTempPath(), $"acta-cal-pub-{Guid.NewGuid():N}.db");
        const string ns = "cal-pub-422";
        try
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
            await using var host = await ActaTestHost.StartAsync(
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

            var calendar = new CalendarLookup(ns, "office-hours");
            const string openAllDay = """
                {
                  "kind": "weekly-availability",
                  "timeZone": "UTC",
                  "weekly": [
                    {
                      "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"],
                      "windows": [["00:00", "24:00"]]
                    }
                  ]
                }
                """;
            var v1 = await host.Jobs.Calendars.SaveDraftAsync(calendar, CalendarRoleCode.Availability, openAllDay, ct: ct);
            Assert.Equal(ControlAction.Applied, v1.Action);
            var pub1 = await host.Jobs.Calendars.PublishAsync(calendar, v1.Version!.Value, ct: ct);
            Assert.Equal(ControlAction.Applied, pub1.Action);

            // Bind a dynamic cron schedule at 03:00 UTC to `office-hours`.
            var upserted = await host.Jobs.Schedules.UpsertAsync(
                new ScheduleLookup(ns, "code-schedule-per-occurrence", "night-run"),
                new UpsertScheduleRequest(Expression: "0 3 * * *", TimeZoneId: "UTC", Availability: "office-hours"),
                ct
            );
            Assert.Equal(ControlAction.Applied, upserted.Action);

            // Save a v2 draft that only opens 09:00-17:00 UTC (never intersects 03:00 UTC).
            const string daytimeOnly = """
                {
                  "kind": "weekly-availability",
                  "timeZone": "UTC",
                  "weekly": [
                    {
                      "days": ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"],
                      "windows": [["09:00", "17:00"]]
                    }
                  ]
                }
                """;
            var v2 = await host.Jobs.Calendars.SaveDraftAsync(calendar, CalendarRoleCode.Availability, daytimeOnly, ct: ct);
            Assert.Equal(ControlAction.Applied, v2.Action);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(host.Jobs);
            var app = builder.Build();
            app.MapActaApi("/acta/api", o =>
            {
                o.EnableControls = true;
                o.LocalOnly = false;
                o.Advanced.UnsafeAllowAnonymousRemoteAccess = true;
            });
            await app.StartAsync(ct);
            await using (app)
            {
                var client = app.GetTestClient();
                using var req = new HttpRequestMessage(HttpMethod.Post, $"/acta/api/v1/calendars/{ns}/office-hours/publish")
                {
                    Content = JsonContent.Create(new { candidateVersion = v2.Version!.Value, expectedCurrentVersion = v1.Version!.Value }),
                };
                req.Headers.Add("X-Acta-Control", "true");

                var resp = await client.SendAsync(req, ct);
                var body = await resp.Content.ReadAsStringAsync(ct);

                Assert.Equal(HttpStatusCode.UnprocessableEntity, resp.StatusCode);
                Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
                Assert.Contains("Evaluation failed.", body, StringComparison.Ordinal);
                Assert.Contains("night-run", body, StringComparison.Ordinal);
            }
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
