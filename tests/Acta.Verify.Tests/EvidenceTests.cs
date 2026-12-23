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
