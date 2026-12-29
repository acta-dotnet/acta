using System.Globalization;
using System.Text.Json;
using Acta.Testing;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Cli;

/// <summary>
/// Parser, formatter, and SQLite runner tests for <c>jobs schedule &lt;list|get|upsert|remove|trigger|preview&gt;</c>.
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
                "catch-up-all",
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
        Assert.Equal(MisfireStrategy.CatchUpAll, cmd.Schedule.MisfireStrategy);
        Assert.Equal(3, cmd.Schedule.MaxOutstanding);
        Assert.Equal(ScheduleFullBehavior.Skip, cmd.Schedule.FullBehavior);
        Assert.Equal(TimeSpan.FromMinutes(10), cmd.Schedule.ExpireAfter);
        Assert.Equal(ScheduleExpireAction.Continue, cmd.Schedule.ExpireAction);
        Assert.Equal("office-hours", cmd.Schedule.Availability);
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), cmd.Schedule.StartAtUtc);
        Assert.Equal(new DateTimeOffset(2028, 1, 1, 0, 0, 0, TimeSpan.Zero), cmd.Schedule.EndBeforeUtc);
        Assert.Equal("acme", cmd.Schedule.TenantName);
        Assert.Equal("{\"tag\":\"vip\"}", cmd.Schedule.InputJson);
        Assert.Equal("Acme daily digest", cmd.Schedule.Description);
    }

    [Fact]
    public void List_get_remove_and_trigger_parse_cleanly()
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
        Assert.Equal(ScheduleOrigin.Dynamic, listCmd.Schedule.Origin);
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

        Assert.True(
            CliCommandParser.TryParse(
                ["schedule", "trigger", "billing/digest/acme", "--reason", "Rerun", "--actor", "ops", "--json"],
                out var triggerCmd,
                out var triggerErr
            ),
            triggerErr
        );
        Assert.Equal(CliVerb.ScheduleTrigger, triggerCmd.Verb);
        Assert.False(triggerCmd.IsRead);
        Assert.Equal("billing/digest/acme", triggerCmd.Target);
        Assert.Equal("Rerun", triggerCmd.Reason);
        Assert.Equal("ops", triggerCmd.Actor);
        Assert.True(triggerCmd.Json);
    }

    private const string OnlyList = " is only valid for 'jobs schedule list'.";
    private const string OnlyUpsert = " is only valid for 'jobs schedule upsert'.";

    private static readonly string[] Upsert = ["schedule", "upsert", "a/b/c", "--expression", "5m"];
    private static readonly string[] Get = ["schedule", "get", "a/b/c"];
    private static readonly string[] Preview = ["schedule", "preview", "a/b/c"];

    // A flag out of place, or a value it cannot take, is refused with the sentence that names it, never skipped.
    public static TheoryData<string[], string> Refused =>
        new()
        {
            { ["schedule"], "Verb 'schedule' requires a subcommand: list, get, upsert, remove, trigger, or preview." },
            { ["schedule", "unknown"], "Unknown schedule subcommand 'unknown'. Expected: list, get, upsert, remove, trigger, or preview." },
            { ["schedule", "get"], "'jobs schedule get' requires a schedule path '<ns>/<job>/<name>'." },
            {
                ["schedule", "get", "only-two/parts"],
                "'only-two/parts' is not a valid schedule path. Expected '<namespace>/<job>/<schedule>'."
            },
            { ["schedule", "get", "a/ /c"], "'a/ /c' is not a valid schedule path. Expected '<namespace>/<job>/<schedule>'." },
            { [.. Get, "extra"], "Unexpected argument 'extra'." },
            { [.. Get, "--bogus"], "Unknown flag '--bogus'." },
            { ["schedule", "list", "stray"], "Unexpected argument 'stray'. 'jobs schedule list' takes flags only." },
            { ["schedule", "list", "--ns"], "Flag '--ns' requires a value." },
            { [.. Upsert, "--actor"], "Flag '--actor' requires a value." },
            { [.. Get, "--all"], "Flag '--all'" + OnlyList },
            { [.. Get, "--ns", "x"], "Flag '--ns'" + OnlyList },
            { [.. Get, "--job", "x"], "Flag '--job'" + OnlyList },
            { [.. Get, "--origin", "dynamic"], "Flag '--origin'" + OnlyList },
            { [.. Get, "--take", "5"], "Flag '--take'" + OnlyList },
            { [.. Get, "--after", "x"], "Flag '--after'" + OnlyList },
            { [.. Get, "--tenant", "x"], "Flag '--tenant' is only valid for 'jobs schedule list' and 'jobs schedule upsert'." },
            { [.. Get, "--reason", "x"], "Flag '--reason' is not valid for 'jobs schedule get'." },
            { ["schedule", "list", "--actor", "x"], "Flag '--actor' is not valid for 'jobs schedule list'." },
            { [.. Upsert, "--actor", " "], "Flag '--actor' requires a name." },
            { [.. Get, "--expression", "5m"], "Flag '--expression'" + OnlyUpsert },
            { [.. Get, "--calendar", "x"], "Flag '--calendar'" + OnlyUpsert },
            { [.. Get, "--tz", "UTC"], "Flag '--tz'" + OnlyUpsert },
            { [.. Get, "--misfire", "skip"], "Flag '--misfire'" + OnlyUpsert },
            { [.. Get, "--max-outstanding", "2"], "Flag '--max-outstanding'" + OnlyUpsert },
            { [.. Get, "--full", "skip"], "Flag '--full'" + OnlyUpsert },
            { [.. Get, "--expire-after", "10m"], "Flag '--expire-after'" + OnlyUpsert },
            { [.. Get, "--expire-action", "pause"], "Flag '--expire-action'" + OnlyUpsert },
            { [.. Get, "--availability", "x"], "Flag '--availability'" + OnlyUpsert },
            { [.. Get, "--start", "2027-01-01T00:00:00Z"], "Flag '--start'" + OnlyUpsert },
            { [.. Get, "--end", "2027-01-01T00:00:00Z"], "Flag '--end'" + OnlyUpsert },
            { [.. Get, "--input", "{}"], "Flag '--input'" + OnlyUpsert },
            { [.. Get, "--description", "x"], "Flag '--description'" + OnlyUpsert },
            { [.. Get, "--from", "2027-01-01T00:00:00Z"], "Flag '--from' is only valid for 'jobs schedule preview'." },
            { [.. Get, "--count", "5"], "Flag '--count' is only valid for 'jobs schedule preview'." },
            { ["schedule", "preview"], "'jobs schedule preview' requires a schedule path '<ns>/<job>/<name>'." },
            { [.. Preview, "--count"], "Flag '--count' requires a value." },
            { [.. Preview, "--count", "0"], "Flag '--count' requires a positive integer." },
            { [.. Preview, "--count", "many"], "Flag '--count' requires a positive integer." },
            { [.. Preview, "--from"], "Flag '--from' requires a value." },
            { [.. Preview, "--from", "tomorrow"], "Flag '--from' requires an ISO-8601 UTC timestamp (e.g. '2027-01-01T00:00:00Z')." },
            { [.. Preview, "--from", "26.3.2027"], "Flag '--from' requires an ISO-8601 UTC timestamp (e.g. '2027-01-01T00:00:00Z')." },
            { [.. Preview, "--actor", "x"], "Flag '--actor' is not valid for 'jobs schedule preview'." },
            { ["schedule", "list", "--origin", "bogus"], "Flag '--origin' requires 'declared' or 'dynamic'." },
            { ["schedule", "list", "--origin", "unspecified"], "Flag '--origin' requires 'declared' or 'dynamic'." },
            { ["schedule", "list", "--take", "0"], "Flag '--take' requires a positive integer." },
            { ["schedule", "list", "--take", "many"], "Flag '--take' requires a positive integer." },
            { ["schedule", "upsert", "a/b/c"], "'jobs schedule upsert' requires exactly one of '--expression' or '--calendar'." },
            { [.. Upsert, "--calendar", "cal"], "'jobs schedule upsert' requires exactly one of '--expression' or '--calendar'." },
            { [.. Upsert, "--misfire", "nope"], "Flag '--misfire' requires skip, catch-up-once, catch-up-latest, or catch-up-all." },
            { [.. Upsert, "--misfire", "unspecified"], "Flag '--misfire' requires skip, catch-up-once, catch-up-latest, or catch-up-all." },
            { [.. Upsert, "--max-outstanding", "0"], "Flag '--max-outstanding' requires an integer >= 1." },
            { [.. Upsert, "--full", "unspecified"], "Flag '--full' requires 'wait' or 'skip'." },
            { [.. Upsert, "--expire-action", "unspecified"], "Flag '--expire-action' requires 'continue' or 'pause'." },
            { [.. Upsert, "--expire-after", "1500ms"], ExpireAfterRule },
            { [.. Upsert, "--expire-after", "0"], ExpireAfterRule },
            { [.. Upsert, "--expire-after", "soon"], ExpireAfterRule },
            { [.. Upsert, "--start", "soon"], "Flag '--start' requires an ISO-8601 UTC timestamp (e.g. '2027-01-01T00:00:00Z')." },
            { [.. Upsert, "--end", "later"], "Flag '--end' requires an ISO-8601 UTC timestamp (e.g. '2028-01-01T00:00:00Z')." },
            // A date an operator's own culture writes: read loosely, 11.12.2026 is 12 November.
            { [.. Upsert, "--start", "11.12.2026"], "Flag '--start' requires an ISO-8601 UTC timestamp (e.g. '2027-01-01T00:00:00Z')." },
            { [.. Upsert, "--start", "12/11/2026"], "Flag '--start' requires an ISO-8601 UTC timestamp (e.g. '2027-01-01T00:00:00Z')." },
            { [.. Upsert, "--end", "Jan 1 2028"], "Flag '--end' requires an ISO-8601 UTC timestamp (e.g. '2028-01-01T00:00:00Z')." },
            {
                [.. Upsert, "--end", "2028-01-01 00:00:00"],
                "Flag '--end' requires an ISO-8601 UTC timestamp (e.g. '2028-01-01T00:00:00Z')."
            },
        };

    private const string ExpireAfterRule =
        "Flag '--expire-after' requires a positive whole-second duration (e.g. '10m', 'PT10M', or '600').";

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_refused_schedule_command_names_its_mistake(string[] args, string expected)
    {
        Assert.False(CliCommandParser.TryParse(args, out _, out var error));
        Assert.Equal(expected, error);
    }

    [Fact]
    public void A_bare_command_parses_with_its_defaults_and_a_flag_takes_the_value_after_it()
    {
        Assert.True(CliCommandParser.TryParse(["schedule", "list"], out var bare, out var bareError), bareError);
        Assert.False(bare.Schedule!.All);
        Assert.False(bare.Json);
        Assert.Null(bare.Take);

        Assert.True(CliCommandParser.TryParse(["schedule", "list", "--after", "cursor-1"], out var paged, out var pagedError), pagedError);
        Assert.Equal("cursor-1", paged.Cursor);

        Assert.True(
            CliCommandParser.TryParse(
                [
                    "schedule",
                    "upsert",
                    "a/b/c",
                    "--calendar",
                    "cal",
                    "--max-outstanding",
                    "1",
                    "--expire-after",
                    "600",
                    "--start",
                    "2027-01-01T00:00:00",
                ],
                out var upsert,
                out var upsertError
            ),
            upsertError
        );
        Assert.Equal("cal", upsert.Schedule!.Calendar);
        Assert.Null(upsert.Schedule.Expression);
        Assert.Equal(1, upsert.Schedule.MaxOutstanding);
        Assert.Equal(TimeSpan.FromMinutes(10), upsert.Schedule.ExpireAfter);
        // A timestamp with no offset is read as UTC, whatever zone the operator's machine is in.
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), upsert.Schedule.StartAtUtc);
    }

    [Fact]
    public void Preview_parses_with_its_defaults_and_with_every_option()
    {
        Assert.True(CliCommandParser.TryParse(Preview, out var bare, out var bareError), bareError);
        Assert.Equal((CliVerb.SchedulePreview, "a/b/c"), (bare.Verb, bare.Target));
        Assert.True(bare.IsRead);
        Assert.False(bare.Json);
        Assert.Null(bare.Schedule!.FromUtc);
        Assert.Equal(10, bare.Schedule.Count);

        Assert.True(
            CliCommandParser.TryParse(
                [.. Preview, "--from", "2027-03-26T00:00:00+01:00", "--count", "3", "--json"],
                out var full,
                out var fullError
            ),
            fullError
        );
        Assert.True(full.Json);
        Assert.Equal(new DateTimeOffset(2027, 3, 25, 23, 0, 0, TimeSpan.Zero), full.Schedule!.FromUtc);
        Assert.Equal(3, full.Schedule.Count);

        // As for --start, an instant with no offset is UTC, whatever zone the operator's machine is in.
        Assert.True(CliCommandParser.TryParse([.. Preview, "--from", "2027-03-26T00:00:00"], out var unzoned, out var error), error);
        Assert.Equal(new DateTimeOffset(2027, 3, 26, 0, 0, 0, TimeSpan.Zero), unzoned.Schedule!.FromUtc);
    }

    [Theory]
    [InlineData("2027-03-01", "2027-03-01T00:00:00.0000000+00:00")]
    [InlineData("2027-03-01T08:30", "2027-03-01T08:30:00.0000000+00:00")]
    [InlineData("2027-03-01T08:30:15Z", "2027-03-01T08:30:15.0000000+00:00")]
    [InlineData("2027-03-01T08:30:15.25Z", "2027-03-01T08:30:15.2500000+00:00")]
    [InlineData("2027-03-01T08:30:15+02:00", "2027-03-01T06:30:15.0000000+00:00")]
    [InlineData("2027-03-01T08:30-05:00", "2027-03-01T13:30:00.0000000+00:00")]
    public void A_start_or_end_is_an_iso_8601_date_or_timestamp_read_as_utc(string written, string instant)
    {
        Assert.True(CliCommandParser.TryParse([.. Upsert, "--start", written, "--end", written], out var command, out var error), error);

        Assert.Equal(instant, command.Schedule!.StartAtUtc?.ToString("O", CultureInfo.InvariantCulture));
        Assert.Equal(instant, command.Schedule.EndBeforeUtc?.ToString("O", CultureInfo.InvariantCulture));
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

            // 6. Invalid --input JSON, non-IANA --tz, and invalid --after cursor exit 64 (usage error).
            var (badJsonExit, _, badJsonErr) = await ExecAsync(
                host.Jobs,
                ["schedule", "upsert", $"{ns}/code-schedule-per-occurrence/bad-json", "--expression", "5m", "--input", "{not-json"],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitUsage, badJsonExit);
            Assert.NotEmpty(badJsonErr);

            var (badTzExit, _, badTzErr) = await ExecAsync(
                host.Jobs,
                [
                    "schedule",
                    "upsert",
                    $"{ns}/code-schedule-per-occurrence/bad-tz",
                    "--expression",
                    "0 9 * * *",
                    "--tz",
                    "Central European Standard Time",
                ],
                ct
            );
            Assert.Equal(CliCommandRunner.ExitUsage, badTzExit);
            Assert.Contains("IANA", badTzErr, StringComparison.Ordinal);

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

    [Theory]
    [InlineData("nightly", 0)]
    [InlineData("missing", 2)]
    [InlineData("rejected", 1)]
    public async Task An_upsert_and_a_trigger_exit_by_what_the_store_answered(string schedule, int exit)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"billing/digest/{schedule}";

        var upserted = await ExecAsync(new FakeJobs(), ["schedule", "upsert", path, "--expression", "0 9 * * *"], ct);
        var triggered = await ExecAsync(new FakeJobs(), ["schedule", "trigger", path], ct);

        Assert.Equal((exit, exit), (upserted.ExitCode, triggered.ExitCode));
    }

    [Fact]
    public async Task A_schedule_command_acts_as_the_named_operator_and_as_the_os_user_when_none_is_named()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobs = new FakeJobs();
        var actors = new List<string?>();
        jobs.Schedules.Remove = (_, _, actor, _) =>
        {
            actors.Add(actor);
            return Task.FromResult(new RemoveScheduleResponse(ControlAction.Applied, 2));
        };
        jobs.Schedules.Upsert = (_, _, actor, _) =>
        {
            actors.Add(actor);
            return Task.FromResult(new UpsertScheduleResponse(ControlAction.Applied, true, ScheduleStatus.Active, null, null, 1));
        };

        await ExecAsync(jobs, ["schedule", "remove", "billing/digest/nightly", "--actor", "dana"], ct);
        await ExecAsync(jobs, ["schedule", "remove", "billing/digest/nightly"], ct);
        await ExecAsync(jobs, ["schedule", "upsert", "billing/digest/nightly", "--expression", "5m", "--actor", "dana"], ct);
        await ExecAsync(jobs, ["schedule", "upsert", "billing/digest/nightly", "--expression", "5m"], ct);

        await ExecAsync(jobs, ["schedule", "trigger", "billing/digest/nightly", "--reason", "Rerun", "--actor", "dana"], ct);
        await ExecAsync(jobs, ["schedule", "trigger", "billing/digest/nightly"], ct);

        var osUser = JobControlActor.Operator(Environment.UserName);
        Assert.Equal(["dana", osUser, "dana", osUser], actors);
        Assert.Equal([("nightly", "Rerun", "dana"), ("nightly", null, osUser)], jobs.Schedules.TriggerCalls);
    }

    [Fact]
    public async Task A_preview_starts_from_the_clock_or_from_the_instant_it_is_given()
    {
        var ct = TestContext.Current.CancellationToken;
        var schedules = new PreviewingSchedules();
        var jobs = new FakeJobs { Schedules = schedules };
        var nightly = new ScheduleLookup("billing", "digest", "nightly");

        var fromNow = await ExecAsync(jobs, ["schedule", "preview", "billing/digest/nightly"], ct);
        await ExecAsync(jobs, ["schedule", "preview", "billing/digest/nightly", "--count", "60"], ct);
        await ExecAsync(jobs, ["schedule", "preview", "billing/digest/nightly", "--from", "2027-03-26T00:00:00Z", "--count", "3"], ct);

        Assert.Equal(CliCommandRunner.ExitOk, fromNow.ExitCode);
        Assert.Contains("2026-06-12 09:00:00 +00:00  2026-06-12T09:00:00Z", fromNow.Out, StringComparison.Ordinal);
        Assert.Equal(
            [(nightly, null, 10), (nightly, null, 60), (nightly, new DateTimeOffset(2027, 3, 26, 0, 0, 0, TimeSpan.Zero), 3)],
            schedules.Previews
        );
    }

    [Theory]
    [InlineData]
    [InlineData("--from", "2027-03-26T00:00:00Z")]
    public async Task A_preview_of_a_missing_schedule_answers_as_get_does(params string[] options)
    {
        var ct = TestContext.Current.CancellationToken;
        var jobs = new FakeJobs { Schedules = new PreviewingSchedules() };

        var got = await ExecAsync(jobs, ["schedule", "get", "billing/digest/missing"], ct);
        var previewed = await ExecAsync(jobs, ["schedule", "preview", "billing/digest/missing", .. options], ct);

        Assert.Equal(CliCommandRunner.ExitNotFound, previewed.ExitCode);
        Assert.Equal(got, previewed);
    }

    [Fact]
    public async Task A_schedule_list_reads_live_schedules_and_every_schedule_with_all()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobs = new FakeJobs();
        var liveOnly = new List<bool?>();
        jobs.Schedules.List = (query, _) =>
        {
            liveOnly.Add(query.LiveOnly);
            return Task.FromResult(new ListSchedulesResponse([], null, false, 50, null));
        };

        await ExecAsync(jobs, ["schedule", "list"], ct);
        await ExecAsync(jobs, ["schedule", "list", "--all"], ct);

        Assert.Equal([true, false], liveOnly);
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
