using System.Text.Json;
using Acta.Verify;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Verify.Tests;

public sealed class EvidenceTests
{
    [Fact]
    public void Pending_work_is_distinct_from_lost_acknowledgements_and_wrong_identities()
    {
        HashSet<string> unresolved = ["root"];
        var pending = OutcomeCheck.Reconcile([new("root", "Succeeded", "42", Steps: ["one=1"])], [new("root", "Executing", null)]);
        Assert.Empty(OutcomeCheck.SafetyFailures(pending, unresolved, _ => true));
        Assert.NotEmpty(OutcomeCheck.SafetyFailures([new("missing-identity", "root", false, "missing")], unresolved, _ => true));
        Assert.Empty(OutcomeCheck.SafetyFailures([new("missing-identity", "root", false, "ambiguous")], unresolved, _ => false));
        Assert.NotEmpty(OutcomeCheck.SafetyFailures([new("acknowledged-identity", "root", false, "wrong id")], unresolved, _ => true));
    }

    [Fact]
    public void Backlog_trend_separates_periodic_polling_from_sustained_growth()
    {
        var periodic = Enumerable.Range(0, 300).Select(i => new BacklogSample(i, i % 10)).ToArray();
        var growing = Enumerable.Range(0, 300).Select(i => new BacklogSample(i, i / 5)).ToArray();
        Assert.InRange(BacklogTrend.Slope(periodic, 10)!.Value, -0.0001, 0.0001);
        Assert.InRange(BacklogTrend.Slope(growing, 10)!.Value, 1.99, 2.01);
        Assert.Null(BacklogTrend.Slope([new(0, 1), new(1, 2)], 10));
        Assert.Equal("VALID", Verdicts.Measurement(180, 0, false, 10, 2000, 0.002, 1 / 180.0, 0.001));
        Assert.Equal("UNSTABLE", Verdicts.Measurement(180, 0, false, 10, 2000, 0.02, 1 / 180.0, 0.001));
    }

    [Fact]
    public void A_drains_steady_rate_interpolates_the_20_and_80_percent_crossings()
    {
        // A 100-root cohort on a 10-tick clock: idle for a second, then 50 roots a second.
        DrainSample[] samples = [new(0, 0), new(10, 0), new(20, 50), new(30, 100), new(40, 100)];
        Assert.Equal(14, DrainCurve.Crossing(samples, 20)!.Value, 9);
        Assert.Equal(26, DrainCurve.Crossing(samples, 80)!.Value, 9);
        Assert.Equal(50, DrainCurve.SteadyRate(samples, 100, 10)!.Value, 9);
        // A first sample already past 20% leaves the crossing unknown, not at that sample.
        Assert.Null(DrainCurve.SteadyRate([new(0, 30), new(10, 100)], 100, 10));
    }

    [Fact]
    public void Backlog_counts_each_arrival_from_its_schedule_until_the_completion_curve_reaches_it()
    {
        // Four arrivals scheduled at 0, 5, 8 and 12; completions reach one at 10 and two at 15, and the rest never land.
        long[] scheduled = [0, 5, 8, 12];
        DrainSample[] completed = [new(10, 1), new(15, 2)];
        int[] expected = [1, 2, 2, 2, 2];
        Assert.Equal(
            expected,
            BacklogTrend.Reconstruct(t => scheduled.Count(s => s <= t), completed, 0, 20, 5).Select(s => s.Backlog).ToArray()
        );
    }

    [Fact]
    public void Workers_are_pinned_to_the_highest_efficiency_class_only_on_a_hybrid_cpu()
    {
        // An i9-14900K: eight two-thread performance cores on processors 0-15, sixteen efficiency cores on 16-31.
        (byte, ulong)[] hybrid =
        [
            .. Enumerable.Range(0, 8).Select(core => ((byte)1, 3UL << (2 * core))),
            .. Enumerable.Range(16, 16).Select(processor => ((byte)0, 1UL << processor)),
        ];
        Assert.Equal(0xFFFFUL, HardwareDescription.PerformanceMask(hybrid));
        Assert.Null(HardwareDescription.PerformanceMask([.. Enumerable.Range(0, 8).Select(core => ((byte)0, 3UL << (2 * core)))]));
        Assert.Null(HardwareDescription.PerformanceMask([]));
    }

    [Fact]
    public void Source_state_is_embedded_at_build_time_for_installed_executables()
    {
        var attribute = System
            .Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(
                typeof(VerifyCommand).Assembly
            )
            .Single(a => a.Key == "Acta.Verify.SourceDirty");
        Assert.True(attribute.Value is "true" or "false");
    }

    [Fact]
    public void The_release_suite_keeps_its_written_timings_and_round_trips_its_scenarios()
    {
        var plan = Protocol.Plan("release", ["sqlite", "pg", "mssql"], 1729);
        Assert.Equal(5, plan.Suite.WarmupSeconds);
        Assert.Equal(60, plan.Suite.WindowSeconds);
        Assert.Equal("headlines", plan.Suite.Climbs);
        Assert.Equal(120, plan.Suite.ConfirmSeconds);
        var roundTrip = JsonSerializer.Deserialize(JsonSerializer.Serialize(plan, VerifyJson.Default.RunPlan), VerifyJson.Default.RunPlan)!;
        Assert.Equal(plan.Scenarios.Select(c => c.Id), roundTrip.Scenarios.Select(c => c.Id));
    }

    [Fact]
    public void A_trials_disk_latency_weights_each_sample_by_its_writes()
    {
        DiskCounters.Sample[] samples = [new("1 D:", 1, 100, 50), new("1 D:", 10, 10, 90), new("1 D:", 50, 0, 100)];

        var (mean, p95) = DiskCounters.WriteLatency(samples)!.Value;

        Assert.Equal((1 * 100 + 10 * 10) / 110.0, mean, 9);
        Assert.Equal(10, p95);
        Assert.Null(DiskCounters.WriteLatency([new DiskCounters.Sample("1 D:", 5, 0, 100)]));
    }

    [Fact]
    public void Disk_counters_summarize_write_latency_over_the_samples_that_wrote()
    {
        Assert.Null(DiskCounters.Parse("Get-Counter : no data"));
        string[] lines = ["1 d:|2.5|400|10", "1 d:|0|0|100", "1 d:|3.5|600|20", "0 c:|0.4|5|99"];
        var samples = lines.Select(line => ("pg", DiskCounters.Parse(line)!)).ToArray();

        var summary = DiskCounters.Summarize(samples);

        Assert.Equal("write 3.00 ms mean, 3.50 ms p95, 333 writes/s, 43% idle, 3 samples", summary["pg | 1 d:"]);
        Assert.Equal("write 0.40 ms mean, 0.40 ms p95, 5 writes/s, 99% idle, 1 samples", summary["pg | 0 c:"]);
    }

    [Fact]
    public void Matching_totals_cannot_hide_wrong_identities_or_graph_edges()
    {
        ExpectedOutcome[] expected = [new("root", "Succeeded", "10"), new("child", "Succeeded", "10", "root")];
        ObservedOutcome[] observed = [new("root", "Succeeded", "10"), new("replacement", "Succeeded", "10", "unrelated")];
        var checks = OutcomeCheck.Reconcile(expected, observed);
        Assert.Contains(checks, c => c.Code == "missing-identity" && c.Identity == "child" && !c.Passed);
        Assert.Contains(checks, c => c.Code == "unexpected-identity" && c.Identity == "replacement" && !c.Passed);
    }

    [Fact]
    public void Correct_count_with_wrong_checkpoint_output_fails()
    {
        var checks = OutcomeCheck.Reconcile(
            [new("root", "Succeeded", "10", Steps: ["one=7"])],
            [new("root", "Succeeded", "10", Steps: ["one=8"])]
        );
        Assert.Contains(checks, c => c.Code == "committed-steps" && !c.Passed);
    }

    [Fact]
    public void Window_is_half_open_and_drain_does_not_change_window_count()
    {
        Assert.False(Verdicts.InWindow(99, 100, 200));
        Assert.True(Verdicts.InWindow(100, 100, 200));
        Assert.True(Verdicts.InWindow(199, 100, 200));
        Assert.False(Verdicts.InWindow(200, 100, 200));
        Assert.False(Verdicts.InWindow(250, 100, 200));
    }

    [Fact]
    public void Generator_and_observer_failures_invalidate_measurement_independently()
    {
        Assert.Equal("GENERATOR_LIMITED", Verdicts.Measurement(1000, 2, false, 10, 1000, 0, 0.1, 0.001));
        Assert.Equal("OBSERVER_LIMITED", Verdicts.Measurement(1000, 0, true, 10, 1000, 0, 0.1, 0.001));
        Assert.Equal("UNSTABLE", Verdicts.Measurement(1000, 0, false, 1001, 1000, 0, 0.1, 0.001));
        Assert.Equal("VALID", Verdicts.Measurement(1000, 0, false, 10, 1000, 0, 0.1, 0.001));
    }

    [Fact]
    public void Histogram_never_fabricates_empty_percentiles_and_reports_overflow()
    {
        var histogram = new LatencyHistogram();
        Assert.Null(histogram.Percentile(0.99));
        histogram.Record(double.NaN);
        histogram.Record(-1);
        histogram.Record(double.MaxValue);
        histogram.Record(42);
        Assert.Equal(3, histogram.Snapshot().Overflow);
        Assert.Equal(1, histogram.Snapshot().Count);
        Assert.InRange(histogram.Percentile(0.99)!.Value, 42, 42.25);
        // A snapshot ends at its highest occupied bin, so an evidence file never carries the empty tail.
        Assert.True(histogram.Snapshot().Bins[^1] > 0);
    }

    [Fact]
    public void Missing_coverage_and_unsafe_settings_cannot_pass()
    {
        var missing = CaseResult.Incomplete("throughput", "pg", "verify", "No evidence.");
        Assert.Equal("INCONCLUSIVE", Verdicts.Overall([missing], false, true));
        Assert.Equal("INCONCLUSIVE", Verdicts.Overall([], false, true));
        Assert.Equal("ABORTED", Verdicts.Overall([missing], true, true));
        Assert.Equal(130, Verdicts.ExitCode("ABORTED"));
        Assert.Equal(3, Verdicts.ExitCode("INCONCLUSIVE", true));
    }

    [Fact]
    public void A_recorded_failure_outranks_an_interruption_and_a_harness_error()
    {
        Assert.Equal(1, Verdicts.ExitCode("FAIL", harnessError: true));
        Assert.Equal(130, Verdicts.ExitCode("ABORTED", harnessError: true));
    }

    [Fact]
    public void Scheduled_fault_and_idle_kill_are_not_recovery_evidence()
    {
        Assert.False(OutcomeCheck.FaultCovered(new("claim", [], true, true, true), true));
        Assert.False(OutcomeCheck.FaultCovered(new("claim", ["root"], false, true, true), true));
        Assert.False(OutcomeCheck.FaultCovered(new("claim", ["root"], true, true, false), true));
        Assert.True(OutcomeCheck.FaultCovered(new("claim", ["root"], true, true, true), true));
    }

    [Fact]
    public void Storage_footprint_formats_metrics_and_round_trips_json()
    {
        var footprint = new StorageFootprint(
            "pg",
            LiveBytes: 8_000_000,
            AllocatedBytes: 12_000_000,
            WalOrLogBytes: 4_000_000,
            DeadTuples: 250,
            BloatRatio: 0.05,
            [new TableFootprint("jobs_state", 3_000_000, 5_000_000, 8_000_000, 4_750, 250)]
        );
        var metrics = footprint.ToMetrics(completedRoots: 1000);
        Assert.Equal(8_000_000, metrics["database_live_storage"].Value);
        Assert.Equal(12_000_000, metrics["database_allocated_storage"].Value);
        Assert.Equal(4_000_000, metrics["database_wal_or_log_bytes"].Value);
        Assert.Equal(250, metrics["database_dead_tuples"].Value);
        Assert.Equal(0.05, metrics["database_bloat_ratio"].Value);
        Assert.Equal(8_000, metrics["database_bytes_per_root"].Value);

        var json = JsonSerializer.Serialize(footprint, TrialJson.Default.StorageFootprint);
        var roundTrip = JsonSerializer.Deserialize(json, TrialJson.Default.StorageFootprint)!;
        Assert.Equal(footprint.Provider, roundTrip.Provider);
        Assert.Equal(footprint.LiveBytes, roundTrip.LiveBytes);
        Assert.Equal(footprint.DeadTuples, roundTrip.DeadTuples);
        Assert.Single(roundTrip.Tables);
    }

    [Fact]
    public async Task A_wal_figure_that_could_not_be_read_is_missing_and_not_zero()
    {
        // SQLite has no pg_stat_wal, so the read fails as it does on a PostgreSQL server without the view.
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync(TestContext.Current.CancellationToken);
        var footprint = new StorageFootprint(
            "pg",
            LiveBytes: 8_000_000,
            AllocatedBytes: 12_000_000,
            WalOrLogBytes: await StorageFootprintCollector.ReadWalBytesAsync(db, TestContext.Current.CancellationToken),
            DeadTuples: 250,
            BloatRatio: 0.05,
            []
        );

        var wal = footprint.ToMetrics(completedRoots: 1000)["database_wal_or_log_bytes"];
        Assert.Null(wal.Value);
        Assert.Equal("UNAVAILABLE", wal.Status);
        Assert.Equal(
            "The read of pg_stat_wal failed: PostgreSQL before 14 has no such view, and a role can lack the right to read it.",
            wal.Reason
        );
    }

    [Fact]
    public async Task A_log_figure_that_could_not_be_read_is_missing_and_not_zero()
    {
        // SQLite has no sys.dm_db_log_space_usage, so the read fails as it does for a SQL Server login that may not read the view.
        await using var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync(TestContext.Current.CancellationToken);
        var footprint = new StorageFootprint(
            "mssql",
            LiveBytes: 8_000_000,
            AllocatedBytes: 12_000_000,
            WalOrLogBytes: await StorageFootprintCollector.ReadLogBytesAsync(db, TestContext.Current.CancellationToken),
            DeadTuples: 0,
            BloatRatio: 0.05,
            []
        );

        var log = footprint.ToMetrics(completedRoots: 1000)["database_wal_or_log_bytes"];
        Assert.Null(log.Value);
        Assert.Equal("UNAVAILABLE", log.Status);
        Assert.Equal("The read of sys.dm_db_log_space_usage failed.", log.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("INSERT INTO pg_stat_wal VALUES (NULL); INSERT INTO sys.dm_db_log_space_usage VALUES (NULL);")]
    public async Task A_storage_read_that_answers_no_row_or_null_is_missing_and_not_zero(string answer)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenAsync(
            $"CREATE TABLE pg_stat_wal (wal_bytes); ATTACH ':memory:' AS sys; CREATE TABLE sys.dm_db_log_space_usage (used_log_space_in_bytes); {answer}"
        );

        Assert.Null(await StorageFootprintCollector.ReadWalBytesAsync(db, ct));
        Assert.Null(await StorageFootprintCollector.ReadLogBytesAsync(db, ct));
    }

    [Fact]
    public async Task Dead_rows_are_summed_over_the_trials_schema_and_missing_when_it_lists_no_table()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenAsync(
            """
            CREATE TABLE pg_stat_user_tables (schemaname, n_live_tup, n_dead_tup);
            INSERT INTO pg_stat_user_tables VALUES ('trial', 90, 10), ('trial', 40, 2), ('neighbour', 1, 1000);
            CREATE TABLE pg_stat_wal (wal_bytes);
            INSERT INTO pg_stat_wal VALUES (5000);
            """
        );

        Assert.Equal(new StorageReading(12, 130, 5000), await StorageGrowth.ReadDeadRowsAsync(db, "trial", ct));
        Assert.Null(await StorageGrowth.ReadDeadRowsAsync(db, "dropped", ct));
    }

    [Fact]
    public async Task A_sqlite_files_storage_is_read_while_it_is_open_and_missing_once_its_wal_file_is_gone()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-verify-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        await using var state = new OwnedProvider("sqlite", dir);
        try
        {
            await state.ProvisionAsync(Protocol.Plan("quick", ["sqlite"], 1), false, ct);
            await using (var db = await state.OpenAsync(ct))
            {
                await using var command = db.CreateCommand();
                command.CommandText = "CREATE TABLE rows (value TEXT);";
                await command.ExecuteNonQueryAsync(ct);

                var wal = new FileInfo(Path.Combine(dir, "engine.db-wal")).Length;
                Assert.True(wal > 0);
                Assert.Equal(new StorageReading(wal), await StorageGrowth.ReadAsync(state, ct));
                var open = (await StorageFootprintCollector.CaptureAsync(state, ct))!;
                Assert.Equal(wal, open.WalOrLogBytes);
                Assert.True(open.LiveBytes > 0);
                Assert.True(open.AllocatedBytes >= open.LiveBytes + wal);
                Assert.Equal(0, open.BloatRatio);
                Assert.Null(open.DeadTuples);
            }
            // The last connection to close checkpoints the -wal file and deletes it.
            using (var pool = new SqliteConnection(state.ConnectionString))
            {
                SqliteConnection.ClearPool(pool);
            }

            Assert.Null(await StorageGrowth.ReadAsync(state, ct));
        }
        finally
        {
            await state.DropAsync(CancellationToken.None);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_storage_read_that_failed_whole_leaves_every_metric_missing()
    {
        // A server that was never provisioned has no connection string, so opening it throws.
        await using var state = new OwnedProvider("pg", "unprovisioned");

        var footprint = await StorageFootprintCollector.CaptureAsync(state, TestContext.Current.CancellationToken);

        Assert.All(footprint!.ToMetrics(completedRoots: 1000).Values, metric =>
        {
            Assert.Null(metric.Value);
            Assert.StartsWith("The storage read failed (", metric.Reason);
        });
        Assert.Null(await StorageGrowth.ReadAsync(state, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Storage_is_judged_by_its_growth_against_the_limit()
    {
        // The 50 dead rows of the start are not the trial's: 100 more among 1,000 rows are 10%.
        Assert.True(StorageGrowth.Judge("pg", new(50, 20), new(150, 850), 100, 0.1).Passed);
        var breach = StorageGrowth.Judge("pg", new(50, 20), new(190, 810), 100, 0.1);
        Assert.False(breach.Passed);
        Assert.Equal(
            "Storage is over its limit: the dead rows went from 50 to 190, a growth of 14% of all rows; the limit is 10% of all rows.",
            breach.Detail
        );
        Assert.Equal(0.14, breach.Metrics["storage_growth"].Value);

        const long mb = 1048576;
        var log = StorageGrowth.Judge("mssql", new(200 * mb), new(1200 * mb), 100, 1000 * mb);
        Assert.True(log.Passed);
        Assert.Equal(
            "Storage is within its limit: the used log went from 200.0 MB to 1,200.0 MB, a growth of 1,000.0 MB; the limit is 1,000.0 MB.",
            log.Detail
        );
        Assert.False(StorageGrowth.Judge("mssql", new(200 * mb), new(1200 * mb + 1), 100, 1000 * mb).Passed);
        Assert.False(StorageGrowth.Judge("sqlite", new(0), new(65 * mb), 100, 64 * mb).Passed);
        // A vacuum lowers the dead rows, and a truncation lowers the used log.
        Assert.True(StorageGrowth.Judge("pg", new(50, 20), new(0, 810), 100, 0.1).Passed);
        Assert.True(StorageGrowth.Judge("mssql", new(200 * mb), new(mb), 100, 1000 * mb).Passed);
    }

    [Theory]
    [InlineData("pg", "dead rows", "pg_stat_user_tables")]
    [InlineData("mssql", "used log", "sys.dm_db_log_space_usage")]
    [InlineData("sqlite", "-wal file", "the file beside the database")]
    public void A_storage_figure_unread_at_either_end_fails_and_is_no_number(string provider, string figure, string source)
    {
        var read = new StorageReading(1, 1000);
        foreach (
            var (verdict, when) in new[]
            {
                (StorageGrowth.Judge(provider, null, read, 100, 1e12), "before the first arrival"),
                (StorageGrowth.Judge(provider, read, null, 100, 1e12), "at the drain's end"),
            }
        )
        {
            Assert.False(verdict.Passed);
            Assert.Equal($"Storage could not be judged: the {figure} could not be read {when} ({source}).", verdict.Detail);
            Assert.Null(verdict.Metrics["storage_growth"].Value);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public void Statistics_that_count_fewer_live_rows_than_completed_jobs_were_reset_and_fail(long live)
    {
        var verdict = StorageGrowth.Judge("pg", new(5, 20), new(0, live), 100, 0.1);

        Assert.False(verdict.Passed);
        Assert.Equal(
            $"Storage could not be judged: PostgreSQL counts {live} live rows after 100 completed jobs, so its statistics were reset or never filled (pg_stat_user_tables).",
            verdict.Detail
        );
    }

    [Fact]
    public void Wal_written_per_job_is_missing_when_its_count_was_reset_or_not_read()
    {
        Assert.Equal(70, PerJob(1000, 8000).Value);
        Assert.Null(PerJob(8000, 1000).Value);
        Assert.Null(PerJob(null, 1000).Value);
        Assert.Null(PerJob(1000, null).Value);

        static Metric PerJob(long? start, long? end) =>
            StorageGrowth.Judge("pg", new(0, 20, start), new(0, 800, end), 100, 0.1).Metrics["database_wal_bytes_per_root"];
    }

    private static async Task<SqliteConnection> OpenAsync(string setup)
    {
        var db = new SqliteConnection("Data Source=:memory:");
        await db.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = db.CreateCommand();
        command.CommandText = setup;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return db;
    }

    [Fact]
    public void A_trial_that_completed_nothing_on_unfilled_statistics_writes_no_growth()
    {
        // No dead row among no rows is no number, and a metric that is no number cannot be written.
        var verdict = StorageGrowth.Judge("pg", new(0, 0), new(0, 0), 0, 0.1);

        Assert.False(verdict.Passed);
        Assert.Null(verdict.Metrics["storage_growth"].Value);
    }

    [Fact]
    public void A_server_footprint_is_summed_over_its_tables_and_is_not_read_when_there_are_none()
    {
        var pg = StorageFootprintCollector.Postgres([new("jobs", 800, 200, 1200, 90, 10), new("events", 300, 100, 500, 40, 2)], 5000, 7);
        Assert.Equal(1700, pg.LiveBytes);
        Assert.Equal(5000, pg.AllocatedBytes);
        Assert.Equal(12, pg.DeadTuples);
        Assert.Equal(12 / 142.0, pg.BloatRatio);
        // Statistics that count no row were never filled, so they say nothing of dead rows.
        var unfilled = StorageFootprintCollector.Postgres([new("jobs", 800, 200, 1200, 0, 0)], 5000, 7);
        Assert.Equal(1200, unfilled.LiveBytes);
        Assert.Null(unfilled.DeadTuples);
        Assert.Null(unfilled.BloatRatio);
        var dropped = StorageFootprintCollector.Postgres([], 5000, 7);
        Assert.Null(dropped.LiveBytes);
        Assert.Null(dropped.AllocatedBytes);
        Assert.Null(dropped.DeadTuples);

        var mssql = StorageFootprintCollector.SqlServer([new("jobs", 800, 200, 1200, 90, null), new("events", 300, 100, 500, 40, null)], 9);
        Assert.Equal(1400, mssql.LiveBytes);
        Assert.Equal(1700, mssql.AllocatedBytes);
        Assert.Equal(300 / 1700.0, mssql.BloatRatio);
        Assert.Null(mssql.ToMetrics(completedRoots: 10)["database_dead_tuples"].Value);
        var none = StorageFootprintCollector.SqlServer([], 9);
        Assert.Null(none.LiveBytes);
        Assert.Null(none.AllocatedBytes);
        Assert.Null(none.BloatRatio);
    }

    [Fact]
    public void Endurance_writes_a_storage_limit_for_each_database_and_the_check_suite_widens_postgres_to_every_row()
    {
        var release = Protocol.Plan("release", Protocol.AllProviders, 1729).Scenario("endurance");
        Assert.Equal(0.1, release.SettingOrNull("storage_limit", "pg"));
        Assert.Equal(1073741824, release.SettingOrNull("storage_limit", "mssql"));
        Assert.Equal(67108864, release.SettingOrNull("storage_limit", "sqlite"));
        // A check trial ends before a vacuum has run.
        var check = Protocol.Plan("check", Protocol.AllProviders, 1729).Scenario("endurance");
        Assert.Equal(1, check.SettingOrNull("storage_limit", "pg"));
        Assert.Equal(1073741824, check.SettingOrNull("storage_limit", "mssql"));
        Assert.Equal(67108864, check.SettingOrNull("storage_limit", "sqlite"));
    }

    [Fact]
    public void Competitive_parity_is_standalone_and_endurance_makes_every_handler_write()
    {
        var release = Protocol.Plan("release", Protocol.AllProviders, 1729);
        Protocol.Validate(release);
        Assert.DoesNotContain(release.Scenarios, s => s.Id == "competitive-parity");

        var standalone = Protocol.Plan("ab", Protocol.AllProviders, 1729, ["competitive-parity"]);
        Protocol.Validate(standalone);
        var parity = standalone.Scenario("competitive-parity");
        Assert.Equal(40, parity.Executors);
        Assert.Equal([50, 500, 2000, 4000, 6000], parity.Rates["pg"]);
        Assert.Equal([50, 500, 2000, 4000, 6000], parity.Rates["mssql"]);
        Assert.Equal([50, 500, 2000, 4000, 6000], parity.Rates["sqlite"]);
        Assert.Equal(
            ["drain-noop", "drain-10ms", "unpaced", "latency-50", "latency-500", "latency-2000", "latency-4000", "latency-6000"],
            CompetitiveParityCase.ExpectedPhases(parity, "pg")
        );

        var endurance = release.Scenario("endurance");
        Assert.Equal(900, endurance.Seconds);
        Assert.Equal([700], endurance.Rates["pg"]);
        Assert.Equal([350], endurance.Rates["mssql"]);
        Assert.Equal([56], endurance.Rates["sqlite"]);
        Assert.Equal(20, Protocol.Plan("check", Protocol.AllProviders, 1729).Scenario("endurance").Seconds);
        Assert.All(
            new (string Write, Func<WorkShape, bool> Makes)[]
            {
                ("step", w => w.Steps > 0),
                ("retry", w => w.Failures > 0),
                ("variable", w => w.Variables > 0),
                ("note", w => w.Notes > 0),
                ("progress", w => w.Progress > 0),
                ("timer", w => w.SleepSeconds > 0),
                ("signal wait", w => w.Signal is not null && w.SignalTimeoutSeconds > 0),
                ("child group", w => w.Children > 0),
                ("child call", w => w.CallChildren > 0),
                ("map", w => w.MapChildren > 0),
                ("lock", w => w.Lock),
                ("alert", w => w.Alert),
                ("reschedule", w => w.RescheduleSeconds > 0),
                ("pause", w => w.Control == "pause"),
                ("fail", w => w.Control == "fail"),
                ("cancel", w => w.Control == "cancel"),
                ("reset", w => w.Control == "reset"),
            },
            kind => Assert.True(endurance.Work.Any(kind.Makes), $"endurance makes no {kind.Write} write.")
        );

        var hotKey = release.Scenario("hot-concurrency-key");
        Assert.Equal([1], hotKey.Rates["pg"]);
        Assert.Equal([1], hotKey.Rates["mssql"]);
        Assert.Equal([4], hotKey.Rates["sqlite"]);
    }
}
