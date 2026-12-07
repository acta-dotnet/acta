using System.Text.Json;
using Acta.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Cli;

/// <summary>
/// Parser, formatter, and SQLite runner tests for <c>jobs schedule &lt;list|get|upsert|remove&gt;</c>.
/// </summary>
public sealed class CliScheduleTests
{
    [Fact]
    public void Upsert_parser_captures_every_option()
    {
        var ok = CliCommandParser.TryParse(
            [
                "schedule",
                "upsert",
                "billing/send-digest/acme-daily",
                "--expression",
                "0 9 * * *",
                "--tz",
                "Europe/Ljubljana",
                "--misfire",
                "catch-up-once",
                "--max-outstanding",
                "3",
                "--full",
                "skip",
                "--expire-after",
                "10m",
                "--expire-action",
                "continue",
                "--availability",
                "office-hours",
                "--start",
                "2027-01-01T00:00:00Z",
                "--end",
                "2028-01-01T00:00:00Z",
                "--tenant",
                "acme",
                "--input",
                "{\"tag\":\"vip\"}",
                "--description",
                "Acme daily digest",
                "--reason",
                "Onboarded",
                "--actor",
                "ops-jane",
                "--json",
            ],
            out var cmd,
            out var error
        );

        Assert.True(ok, error);
        Assert.Equal(CliVerb.ScheduleUpsert, cmd.Verb);
        Assert.Equal("billing/send-digest/acme-daily", cmd.Target);
        Assert.Equal("Onboarded", cmd.Reason);
        Assert.Equal("ops-jane", cmd.Actor);
        Assert.True(cmd.Json);
        Assert.NotNull(cmd.Schedule);
        Assert.Equal("0 9 * * *", cmd.Schedule.Expression);
        Assert.Null(cmd.Schedule.Calendar);
        Assert.Equal("Europe/Ljubljana", cmd.Schedule.TimeZoneId);
        Assert.Equal(MisfireStrategyCode.CatchUpOnce, cmd.Schedule.MisfireStrategy);
        Assert.Equal(3, cmd.Schedule.MaxOutstanding);
        Assert.Equal(ScheduleFullBehaviorCode.Skip, cmd.Schedule.FullBehavior);
        Assert.Equal(TimeSpan.FromMinutes(10), cmd.Schedule.ExpireAfter);
        Assert.Equal(ScheduleExpireActionCode.Continue, cmd.Schedule.ExpireAction);
        Assert.Equal("office-hours", cmd.Schedule.Availability);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), cmd.Schedule.StartAtUtc);
        Assert.Equal(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero), cmd.Schedule.EndBeforeUtc);
        Assert.Equal("acme", cmd.Schedule.TenantName);
        Assert.Equal("{\"tag\":\"vip\"}", cmd.Schedule.InputJson);
        Assert.Equal("Acme daily digest", cmd.Schedule.Description);
    }

    [Fact]
    public void List_get_and_remove_parse_cleanly_and_reject_invalid_forms()
    {
        Assert.True(
            CliCommandParser.TryParse(
                [
                    "schedule",
                    "list",
                    "--ns",
                    "billing",
                    "--job",
                    "digest",
                    "--origin",
                    "dynamic",
                    "--tenant",
                    "acme",
                    "--all",
                    "--take",
                    "20",
                    "--json",
                ],
                out var listCmd,
                out var listErr
            ),
            listErr
        );
        Assert.Equal(CliVerb.ScheduleList, listCmd.Verb);
        Assert.True(listCmd.IsRead);
        Assert.Equal("billing", listCmd.Namespace);
        Assert.Equal("digest", listCmd.Schedule!.JobName);
        Assert.Equal(ScheduleOriginCode.Dynamic, listCmd.Schedule.Origin);
        Assert.Equal("acme", listCmd.Schedule.TenantName);
        Assert.True(listCmd.Schedule.All);
        Assert.Equal(20, listCmd.Take);

        Assert.True(CliCommandParser.TryParse(["schedule", "get", "billing/digest/acme"], out var getCmd, out var getErr), getErr);
        Assert.Equal(CliVerb.ScheduleGet, getCmd.Verb);
        Assert.True(getCmd.IsRead);

        Assert.True(
            CliCommandParser.TryParse(
                ["schedule", "remove", "billing/digest/acme", "--reason", "Offboarded", "--actor", "ops"],
                out var remCmd,
                out var remErr
            ),
            remErr
        );
        Assert.Equal(CliVerb.ScheduleRemove, remCmd.Verb);
        Assert.False(remCmd.IsRead);
        Assert.Equal("Offboarded", remCmd.Reason);
        Assert.Equal("ops", remCmd.Actor);

        // Invalid forms
        Assert.False(CliCommandParser.TryParse(["schedule"], out _, out _));
        Assert.False(CliCommandParser.TryParse(["schedule", "unknown"], out _, out _));
        Assert.False(CliCommandParser.TryParse(["schedule", "get", "only-two/parts"], out _, out _));
        Assert.False(CliCommandParser.TryParse(["schedule", "upsert", "a/b/c"], out _, out _));
        Assert.False(CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "5m", "--calendar", "cal"], out _, out _));
        Assert.False(CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "5m", "--misfire", "nope"], out _, out _));
        Assert.False(
            CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "5m", "--max-outstanding", "0"], out _, out _)
        );
        Assert.False(
            CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "5m", "--expire-after", "1500ms"], out _, out _)
        );
        Assert.False(CliCommandParser.TryParse(["schedule", "list", "--origin", "bogus"], out _, out _));
        Assert.False(CliCommandParser.TryParse(["schedule", "list", "--origin", "unspecified"], out _, out _));
        Assert.False(
            CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "5m", "--misfire", "unspecified"], out _, out _)
        );
        Assert.False(
            CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "5m", "--full", "unspecified"], out _, out _)
        );
        Assert.False(
            CliCommandParser.TryParse(["schedule", "upsert", "a/b/c", "--expression", "5m", "--expire-action", "unspecified"], out _, out _)
        );
    }

    [Fact]
    public async Task Runner_round_trips_upsert_get_list_and_remove_against_sqlite()
    {
        var ct = TestContext.Current.CancellationToken;
        var dbPath = Path.Combine(Path.GetTempPath(), $"acta-cli-sched-{Guid.NewGuid():N}.db");
        const string ns = "cli-sched";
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

            await host.Jobs.Tenants.RegisterAsync("acme", ct: ct);

            // 1. Upsert dynamic schedule via CLI (plain output).
            var (upsertExit, upsertOut, upsertErr) = await ExecAsync(
                host.Jobs,
                [
                    "schedule",
                    "upsert",
                    $"{ns}/code-schedule-per-occurrence/acme-daily",
                    "--expression",
                    "0 8 * * *",
                    "--tz",
                    "UTC",
                    "--tenant",
                    "acme",
                    "--input",
                    "{\"tag\":\"from-cli\"}",
                    "--reason",
                    "CLI setup",
                ],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitOk, upsertExit);
            Assert.Empty(upsertErr);
            Assert.Contains("action: applied", upsertOut, StringComparison.Ordinal);
            Assert.Contains("created: true", upsertOut, StringComparison.Ordinal);

            // 2. Get schedule (plain + JSON) shows origin, tenant, and input.
            var (getExit, getOut, _) = await ExecAsync(host.Jobs, ["schedule", "get", $"{ns}/code-schedule-per-occurrence/acme-daily"], ct);
            Assert.Equal(CliCommandRunner.ExitOk, getExit);
            Assert.Contains("origin: dynamic", getOut, StringComparison.Ordinal);
            Assert.Contains("tenant: acme", getOut, StringComparison.Ordinal);
            Assert.Contains("input-format: json", getOut, StringComparison.Ordinal);
            Assert.Contains("from-cli", getOut, StringComparison.Ordinal);

            var (getJsonExit, getJsonOut, _) = await ExecAsync(
                host.Jobs,
                ["schedule", "get", $"{ns}/code-schedule-per-occurrence/acme-daily", "--json"],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitOk, getJsonExit);
            using (var doc = JsonDocument.Parse(getJsonOut))
            {
                Assert.Equal("dynamic", doc.RootElement.GetProperty("origin").GetString());
                Assert.Equal("acme", doc.RootElement.GetProperty("tenantName").GetString());
                Assert.Equal("json", doc.RootElement.GetProperty("inputFormat").GetString());
            }

            // 3. List filtered by --origin dynamic --tenant acme.
            var (listExit, listOut, _) = await ExecAsync(
                host.Jobs,
                ["schedule", "list", "--ns", ns, "--origin", "dynamic", "--tenant", "acme"],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitOk, listExit);
            Assert.Contains("[dynamic]", listOut, StringComparison.Ordinal);
            Assert.Contains("tenant=acme", listOut, StringComparison.Ordinal);
            Assert.Contains("input=yes", listOut, StringComparison.Ordinal);

            // 4. Attempting to remove a code-declared schedule exits 1 (rejected).
            var (rejExit, rejOut, _) = await ExecAsync(host.Jobs, ["schedule", "remove", $"{ns}/code-schedule-mixed/from-attr"], ct);
            Assert.Equal(CliCommandRunner.ExitRejected, rejExit);
            Assert.Contains("action: rejected", rejOut, StringComparison.Ordinal);

            // 5. Removing the dynamic schedule exits 0, then get exits 2 (not found).
            var (remExit, remOut, _) = await ExecAsync(
                host.Jobs,
                ["schedule", "remove", $"{ns}/code-schedule-per-occurrence/acme-daily", "--reason", "Cleanup", "--json"],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitOk, remExit);
            Assert.Contains("\"action\":\"applied\"", remOut, StringComparison.Ordinal);

            var (missingExit, _, missingErr) = await ExecAsync(
                host.Jobs,
                ["schedule", "get", $"{ns}/code-schedule-per-occurrence/acme-daily"],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitNotFound, missingExit);
            Assert.DoesNotContain("job not found", missingErr, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("schedule '", missingErr, StringComparison.Ordinal);

            // 6. Invalid --input JSON and invalid --after cursor exit 64 (usage error).
            var (badJsonExit, _, badJsonErr) = await ExecAsync(
                host.Jobs,
                ["schedule", "upsert", $"{ns}/code-schedule-per-occurrence/bad-json", "--expression", "5m", "--input", "{not-json"],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitUsage, badJsonExit);
            Assert.NotEmpty(badJsonErr);

            var (badCursorExit, _, badCursorErr) = await ExecAsync(
                host.Jobs,
                ["schedule", "list", "--ns", ns, "--after", "not-a-valid-cursor"],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitUsage, badCursorExit);
            Assert.NotEmpty(badCursorErr);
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

    private static async Task<(int ExitCode, string Out, string Err)> ExecAsync(IJobs jobs, string[] args, CancellationToken ct)
    {
        Assert.True(CliCommandParser.TryParse(args, out var cmd, out var parseErr), parseErr);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliCommandRunner(jobs, [], ["cli-sched"], stdout, stderr);
        var code = await runner.RunAsync(cmd, ct);
        return (code, stdout.ToString(), stderr.ToString());
    }
}
