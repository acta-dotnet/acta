using System.Globalization;
using System.Text.Json;
using Acta.Verify;
using Xunit;

namespace Acta.Verify.Tests;

public sealed class RecoveryTests : IDisposable
{
    private static readonly string[] MachineKeys =
    [
        "os",
        "architecture",
        "runtime",
        "cpu_model",
        "processor_count",
        "physical_cores",
        "gc_server",
        "compilation_mode",
        "worker_compilation_mode",
        "build_configuration",
        "machine_name",
        "memory_available_to_runtime_bytes",
        "filesystem",
    ];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "acta-verify-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Interrupted_passing_journal_cannot_be_promoted_to_pass_and_tampering_is_detected()
    {
        var bundle = Create();
        foreach (var row in HarnessControls.Run(Protocol.Plan("quick", ["sqlite"], 1729), bundle))
        {
            bundle.AppendCase(row);
        }
        File.AppendAllText(bundle.Resolve("cases.jsonl"), "{\"interrupted\":");
        var recovered = EvidenceRecovery.FinalizeInterrupted(bundle.DirectoryPath);
        Assert.Equal("ABORTED", recovered.Status);
        Assert.Contains(recovered.Cases, c => c.Id == "checkpoint-depths" && c.Status == "INCONCLUSIVE");
        Assert.Equal("ABORTED", BundleVerifier.Load(bundle.DirectoryPath).Status);
        File.AppendAllText(bundle.Resolve("environment.json"), " ");
        Assert.Throws<InvalidDataException>(() => BundleVerifier.Load(bundle.DirectoryPath));
    }

    [Fact]
    public void Active_lease_prevents_recovery()
    {
        var bundle = Create();
        using var lease = new FileStream(bundle.Resolve("run.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<ArgumentException>(() => EvidenceRecovery.FinalizeInterrupted(bundle.DirectoryPath));
        Assert.False(File.Exists(bundle.Resolve("result.json")));
    }

    [Fact]
    public void Interrupted_run_keeps_missing_measurement_phases_visible_after_verification_passed()
    {
        var plan = Protocol.Plan("release", ["sqlite"], 1729, ["throughput"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.AppendCase(new("throughput", "sqlite", "verify", 1, "PASS", null, "PASS", "PASS", "COMPLETE", "NOT_MEASURED", [], []));
        var result = EvidenceRecovery.FinalizeInterrupted(bundle.DirectoryPath);
        Assert.Equal("ABORTED", result.Status);
        Assert.Contains(result.Cases, c => c.Id == "throughput" && c.Phase == "reconcile" && c.Coverage == "INCOMPLETE");
        Assert.True(result.Coverage.UnresolvedRequiredInstances > 0);
    }

    [Fact]
    public void Known_failure_survives_interruption()
    {
        var bundle = Create();
        bundle.AppendCase(
            CaseResult.Incomplete("checkpoint-depths", "sqlite", "verify", "Synthetic known failure") with
            {
                Status = "FAIL",
                Safety = "FAIL",
            }
        );
        Assert.Equal("FAIL", EvidenceRecovery.FinalizeInterrupted(bundle.DirectoryPath).Status);
    }

    [Fact]
    public void Offline_report_escapes_untrusted_case_text()
    {
        var bundle = Create();
        bundle.AppendCase(
            CaseResult.Incomplete("checkpoint-depths", "sqlite", "verify", "<script>alert('case')</script>") with
            {
                Status = "FAIL",
                Safety = "FAIL",
            }
        );
        EvidenceRecovery.FinalizeInterrupted(bundle.DirectoryPath);
        var html = File.ReadAllText(bundle.Resolve("report.html"));
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("")]
    [InlineData("../escape")]
    public void Run_identity_cannot_escape_its_root(string identity) =>
        Assert.Throws<ArgumentException>(() => new EvidenceBundle(_root, identity));

    [Fact]
    public void Successful_cohort_checks_are_compact_but_every_failure_identity_is_retained()
    {
        var expected = Enumerable.Range(0, 10000).Select(i => new ExpectedOutcome("root-" + i, "Succeeded", "42")).ToArray();
        var observed = expected.Select(e => new ObservedOutcome(e.Key, e.Status, e.Result)).ToArray();
        var valid = OutcomeCheck.Reconcile(expected, observed);
        Assert.All(valid, c => Assert.True(c.Passed));
        Assert.True(valid.Length < 20);
        observed[4321] = observed[4321] with { Result = "wrong" };
        Assert.Contains(OutcomeCheck.Reconcile(expected, observed), c => !c.Passed && c.Identity == "root-4321");
    }

    [Fact]
    public void Report_answers_first_with_the_verdict_table_and_the_claim_line()
    {
        var plan = Protocol.Plan("release", ["pg"], 1729, ["drain", "throughput"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write(
            "environment.json",
            new Dictionary<string, string> { ["cpu_model"] = "Test CPU" },
            VerifyJson.Default.DictionaryStringString
        );
        Finish(
            bundle,
            "PASS",
            [
                Trial("drain", "measure", "VALID", new() { ["db_steady_drain_rate"] = new(70_000, "roots/s") }),
                Trial("throughput", "measure", "VALID", Rate(10_000, 10_000, 900)),
                Trial("throughput", "measure", "UNSTABLE", Rate(11_500, 10_350, 2500, backlog: 840)),
                Trial("throughput", "confirm", "UNSTABLE", Rate(10_000, 9_500, 2_600)),
                Trial("throughput", "confirm", "VALID", Rate(9_530, 9_560, 1_000)),
            ]
        );
        var report = File.ReadAllText(bundle.Resolve("report.md"));
        Assert.StartsWith("# Acta Verify: PASS", report, StringComparison.Ordinal);
        Assert.Contains("| Throughput | 9,530 jobs/s |", report, StringComparison.Ordinal);
        Assert.Contains("| Drain | 70,000 jobs/s |", report, StringComparison.Ordinal);
        Assert.Contains(
            "> **9,530 fully executed, durably completed jobs per second** on PostgreSQL: 4 workers polling for work,",
            report,
            StringComparison.Ordinal
        );
        Assert.Contains("missed: backlog grew 840 jobs/s", report, StringComparison.Ordinal);
        Assert.Contains("Result: PostgreSQL 9,530 jobs/s.", report, StringComparison.Ordinal);
        Assert.True(
            report.IndexOf("## Performance", StringComparison.Ordinal)
                < report.IndexOf("## How this run was made", StringComparison.Ordinal)
        );

        static Dictionary<string, Metric> Rate(double offered, double completed, double p99, double backlog = 0) =>
            new()
            {
                ["offered_rate"] = new(offered, "roots/second"),
                ["window_completed_rate"] = new(completed, "roots/second"),
                ["primary_latency_p99"] = new(p99, "milliseconds"),
                ["backlog_slope"] = new(backlog, "roots/second"),
                ["backlog_slope_tolerance"] = new(offered / 100, "roots/second"),
                ["scheduled_window_seconds"] = new(20, "seconds"),
                ["worker_processes"] = new(4, "processes"),
            };
    }

    private static CaseResult Trial(string id, string phase, string measurement, Dictionary<string, Metric> metrics) =>
        new(id, "pg", phase, 1, "PASS", null, "PASS", "PASS", "COMPLETE", measurement, metrics, ["histories/trial-checks.json"]);

    [Fact]
    public void The_site_benchmark_page_is_the_published_record()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Acta.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repository root above the test binaries.");
        }
        var record = File.ReadAllText(Path.Combine(root, "docs", "reference", "benchmark.md"));
        var page = File.ReadAllText(Path.Combine(root, "site", "benchmark.html")).Replace("\r\n", "\n", StringComparison.Ordinal);
        var frame = File.ReadAllText(Path.Combine(root, "site", "start.html"));
        // `acta-verify publish` writes both, framed by the header and footer the site's pages share.
        Assert.Equal(Report.SitePage(record, frame), page);
    }

    [Fact]
    public async Task Report_returns_the_exit_code_the_run_returned_for_a_harness_error()
    {
        var bundle = Create();
        Finish(bundle, "INCONCLUSIVE", [], harnessError: true);
        Assert.Equal(3, await VerifyCommand.RunAsync(["report", bundle.DirectoryPath], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Compare_flags_a_lower_held_rate_a_slower_p99_and_a_rate_held_only_before()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseline = Measured((50, "VALID", 900), (100, "VALID", 1000));
        Assert.Equal(0, await VerifyCommand.RunAsync(["compare", baseline, Measured((50, "VALID", 900), (100, "VALID", 1050))], ct));
        Assert.Equal(1, await VerifyCommand.RunAsync(["compare", baseline, Measured((50, "VALID", 900), (100, "UNSTABLE", 1000))], ct));
        Assert.Equal(1, await VerifyCommand.RunAsync(["compare", baseline, Measured((50, "VALID", 900), (100, "VALID", 1500))], ct));
        Assert.Equal(1, await VerifyCommand.RunAsync(["compare", baseline, Measured((50, "UNSTABLE", 900))], ct));
        var quicker = Measured((50, "VALID", 900), (100, "VALID", 500));
        Assert.Equal(0, await VerifyCommand.RunAsync(["compare", baseline, quicker], ct));
        Assert.Contains("faster: p99 1.0 s, now 500 ms at 100/s", File.ReadAllText(Path.Combine(quicker, "compare.md")));
        // A different seed is a different workload, so the bundles are not comparable.
        Assert.Equal(2, await VerifyCommand.RunAsync(["compare", baseline, Measured(7, (50, "VALID", 900))], ct));
    }

    [Fact]
    public async Task Compare_reads_a_patch_of_the_same_runtime_as_the_same_machine_and_a_new_major_as_another()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseline = Measured(".NET 10.0.14", (50, "VALID", 900));
        Assert.Equal(0, await VerifyCommand.RunAsync(["compare", baseline, Measured(".NET 10.0.15", (50, "VALID", 900))], ct));
        Assert.Equal(2, await VerifyCommand.RunAsync(["compare", baseline, Measured(".NET 11.0.0", (50, "VALID", 900))], ct));
    }

    [Fact]
    public async Task Compare_writes_a_scenario_that_no_longer_passes_and_skips_one_whose_settings_changed()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseline = Measured((50, "VALID", 900));

        var failing = Measured(Protocol.Plan("quick", ["pg"], 1729, ["three-steps"]), "FAIL", (50, "VALID", 900));
        Assert.Equal(1, await VerifyCommand.RunAsync(["compare", baseline, failing], ct));
        var compared = File.ReadAllText(Path.Combine(failing, "compare.md"));
        Assert.Contains("- **Three persisted steps** on PostgreSQL: fail, before pass.", compared);
        // The failed trial held its rate, so nothing calls it slower.
        Assert.Contains("| 50/s offered | failed | | not compared: a trial failed |", compared);

        // A value written for another database leaves this one's scenario as it was.
        var other = Protocol.Plan("quick", ["pg"], 1729, ["three-steps"]);
        var sqliteOnly = new Dictionary<string, string> { ["sqlite"] = "not written" };
        Assert.Equal(
            0,
            await VerifyCommand.RunAsync(
                [
                    "compare",
                    baseline,
                    Measured(other with { Scenarios = [other.Scenarios[0] with { Skip = sqliteOnly }] }, "PASS", (50, "VALID", 900)),
                ],
                ct
            )
        );

        var plan = Protocol.Plan("quick", ["pg"], 1729, ["three-steps"]);
        var changed = Measured(plan with { Scenarios = [plan.Scenarios[0] with { P99Ms = 1 }] }, "PASS", (50, "VALID", 900));
        Assert.Equal(2, await VerifyCommand.RunAsync(["compare", baseline, changed], ct));
        Assert.Contains(
            "- **Three persisted steps** on PostgreSQL: the scenario changed.",
            File.ReadAllText(Path.Combine(changed, "compare.md"))
        );
    }

    [Fact]
    public void A_missed_rate_is_a_number_and_what_did_not_pass_leaves_out_a_check_that_repeats_its_cause()
    {
        var plan = Protocol.Plan("quick", ["pg", "sqlite"], 1729, ["three-steps"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write("histories/trial-checks.json", new[] { new Check("trial", "root", true, "") }, VerifyJson.Default.CheckArray);
        static CaseResult Row(
            string provider,
            string phase,
            string status,
            string measurement,
            string? reason,
            int pass = 0,
            double p99 = 1000,
            double slope = 0
        ) =>
            new(
                "three-steps",
                provider,
                phase,
                pass,
                status,
                reason,
                "PASS",
                "PASS",
                "COMPLETE",
                measurement,
                phase == "measure"
                    ? new()
                    {
                        ["offered_rate"] = new(40, "roots/second"),
                        ["primary_latency_p99"] = new(p99, "milliseconds"),
                        ["backlog_slope"] = new(slope, "roots/second"),
                        ["backlog_slope_tolerance"] = new(1, "roots/second"),
                    }
                    : [],
                status == "PASS" ? ["histories/trial-checks.json"] : []
            );
        Finish(
            bundle,
            "FAIL",
            [
                Row("sqlite", "measure", "PASS", "UNSTABLE", null, pass: 1, p99: 6000),
                Row("sqlite", "measure", "PASS", "UNSTABLE", null, pass: 2, slope: 5),
                Row("pg", "verify", "INCONCLUSIVE", "NOT_MEASURED", "Scenario did not finish."),
                Row("pg", "reconcile", "INCONCLUSIVE", "NOT_MEASURED", "Chaos did not show 10 busy kills."),
            ]
        );

        var report = Report.Markdown(bundle.DirectoryPath, BundleVerifier.Load(bundle.DirectoryPath));

        Assert.Contains("missed: p99 6.0 s against a 5.0 s target", report);
        Assert.Contains("missed: backlog grew 5 jobs/s, 1 allowed", report);
        Assert.Contains("Scenario did not finish.", report);
        Assert.DoesNotContain("on SQLite, ", report);
        Assert.DoesNotContain("busy kills", report);
    }

    [Fact]
    public void Storage_is_reported_with_its_limit_and_a_breach_is_worded_as_one()
    {
        var plan = Protocol.Plan("release", ["pg", "mssql", "sqlite"], 1729, ["endurance"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write("histories/trial-checks.json", new[] { new Check("trial", "root", true, "") }, VerifyJson.Default.CheckArray);
        CaseResult Trial(string provider, StorageReading? start, StorageReading? end)
        {
            var storage = StorageGrowth.Judge(provider, start, end, 100, plan.Scenarios[0].Setting("storage_limit", provider));
            return new(
                "endurance",
                provider,
                "measure",
                1,
                storage.Passed ? "PASS" : "FAIL",
                storage.Passed ? null : storage.Detail,
                "PASS",
                "PASS",
                "COMPLETE",
                "VALID",
                new(storage.Metrics) { ["offered_rate"] = new(plan.Scenarios[0].Rates[provider][0], "roots/second") },
                ["histories/trial-checks.json"]
            );
        }
        Finish(
            bundle,
            "FAIL",
            [
                Trial("pg", new(50, 20, 1000), new(190, 810, 8000)),
                Trial("mssql", new(3 * 1048576), null),
                Trial("sqlite", new(0), new(4 * 1048576)),
            ]
        );

        var report = Report.Markdown(bundle.DirectoryPath, BundleVerifier.Load(bundle.DirectoryPath));

        Assert.Contains("| PostgreSQL | 700 | dead rows | 50 | 190 | 14% of all rows | 10% of all rows | 70 |", report);
        Assert.Contains("| SQL Server | 350 | used log | 3.0 MB | not read | not read | 1,024.0 MB | - |", report);
        Assert.Contains("| SQLite | 56 | -wal file | 0.0 MB | 4.0 MB | 4.0 MB | 64.0 MB | - |", report);
        Assert.Contains("on PostgreSQL, fail: Storage is over its limit: the dead rows went from 50 to 190,", report);
        Assert.Contains("on SQL Server, fail: Storage could not be judged: the used log could not be read at the drain's end", report);
        Assert.Contains("Result: PostgreSQL failed; SQL Server failed; SQLite held 56/s offered.", report);
        Assert.DoesNotContain("on SQLite, fail", report);
    }

    [Fact]
    public void A_database_run_again_whole_stands_for_the_run_there_and_reads_pass_after_reruns()
    {
        var directory = Bundle(
            ["pg", "sqlite"],
            "INCONCLUSIVE",
            [Checked("pg", "PASS", null), Checked("sqlite", "INCONCLUSIVE", "Scenario did not finish.")],
            new() { ["chaos pg | 1 d:"] = "PostgreSQL's disk", ["chaos sqlite | 1 d:"] = "SQLite's disk in the stopped run" }
        );
        var run = BundleVerifier.Load(directory);
        var rerun = run with
        {
            RunId = "20261206T070534957Z-rerun",
            Status = "PASS",
            Provenance = run.Provenance with { SourceCommit = new string('1', 40) },
            Scope = new(["sqlite"], ["sqlite"], []),
            Cases = [Checked("sqlite", "PASS", null)],
        };

        var report = Report.Markdown(directory, run, [rerun]);
        var harnessFailed = Report.Markdown(directory, run, [rerun with { HarnessError = true }]);
        var noSelfChecks = Report.Markdown(directory, run with { Cases = [.. run.Cases.Where(c => c.Provider != "harness")] }, [rerun]);

        Assert.StartsWith("# Acta Verify: PASS after reruns", report);
        Assert.Contains("| Correctness | pass | pass |", report);
        Assert.Contains(
            "SQLite's results are from its rerun, started 2026-12-06 07:05 UTC, on commit `111111111`, which changes only Verify and the tests.",
            report
        );
        Assert.Contains("- SQLite's rerun: `20261206T070534957Z-rerun`.", report);
        Assert.DoesNotContain("Scenario did not finish.", report);
        Assert.Contains("PostgreSQL's disk", report);
        Assert.DoesNotContain("SQLite's disk in the stopped run", report);
        Assert.StartsWith("# Acta Verify: INCOMPLETE", harnessFailed);
        Assert.StartsWith("# Acta Verify: INCOMPLETE", noSelfChecks);
    }

    [Fact]
    public void A_rerun_of_the_whole_suite_stands_for_a_database_only_when_it_passed_there_on_the_same_engine_and_machine()
    {
        var plan = Protocol.Plan("release", ["pg", "sqlite"], 1729);
        var again = Protocol.Plan("release", ["sqlite"], 1729);
        var run = Result(
            plan,
            "INCONCLUSIVE",
            "a",
            Checked("pg", "PASS", null),
            Checked("sqlite", "INCONCLUSIVE", "Scenario did not finish.")
        );
        var rerun = Result(again, "PASS", "b", Checked("sqlite", "PASS", null));
        string? Refusal(RunResult run, RunResult rerun, RunPlan? rerunPlan = null, string machine = "cpu", bool sameEngine = true) =>
            VerifyCommand.Refusal(run, plan, "cpu", rerun, rerunPlan ?? again, machine, sameEngine);

        Assert.Null(Refusal(run, rerun));
        Assert.Contains("did not pass", Refusal(run, rerun with { Status = "INCONCLUSIVE" }));
        Assert.Contains("another machine", Refusal(run, rerun, machine: "another cpu"));
        Assert.Contains("changes more than Verify", Refusal(run, rerun, sameEngine: false));
        Assert.Contains("uncommitted changes", Refusal(run, rerun with { Provenance = run.Provenance with { SourceDirty = true } }));
        Assert.Contains("uncommitted changes", Refusal(run with { Provenance = run.Provenance with { SourceDirty = true } }, rerun));
        Assert.Contains("a database the run did not", Refusal(run, rerun with { Scope = new(["mssql"], ["mssql"], []) }));
        Assert.Contains(
            "never for a failure",
            Refusal(run with { Cases = [Checked("sqlite", "FAIL", "Ledger checks returned 1 violation.")] }, rerun)
        );
        Assert.Contains("left out some of the suite", Refusal(run, rerun, Protocol.Plan("release", ["sqlite"], 1729, ["three-steps"])));
        // As many scenarios as the suite holds are not the suite when one has another name.
        var renamed = again with { Scenarios = [.. again.Scenarios.Skip(1), again.Scenarios[0] with { Id = "another" }] };
        Assert.Contains("left out some of the suite", Refusal(run, rerun, renamed));
    }

    /// <summary>
    /// A finished bundle of the one scenario checkpoint-depths on <paramref name="providers"/>, its harness self-checks
    /// passed, with its disk record if given.
    /// </summary>
    private string Bundle(string[] providers, string status, CaseResult[] cases, Dictionary<string, string>? disk = null)
    {
        var plan = Protocol.Plan("release", providers, 1729, ["checkpoint-depths"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write("histories/trial-checks.json", new[] { new Check("trial", "root", true, "") }, VerifyJson.Default.CheckArray);
        if (disk is not null)
        {
            bundle.Write("histories/host-disk.json", disk, VerifyJson.Default.DictionaryStringString);
        }
        var selfChecks = HarnessControls.Names.Select(name => Checked("harness", "PASS", null) with { Id = name, Phase = "self_test" });
        Finish(bundle, status, [.. selfChecks, .. cases]);
        return bundle.DirectoryPath;
    }

    /// <summary>A run's result on commit <paramref name="commit"/>, repeated to 40 characters, with no bundle behind it.</summary>
    private static RunResult Result(RunPlan plan, string status, string commit, params CaseResult[] cases) =>
        new(
            "acta-verify.result/1",
            plan.RunId,
            "real_execution",
            status,
            new(plan.ProtocolId, plan.ProtocolSha256, "", string.Concat(Enumerable.Repeat(commit, 40)), false, [], "environment.json"),
            new(plan.Providers, status == "PASS" ? plan.Providers : [], []),
            new(cases.Length, 0, 0, 0),
            new(Protocol.DurabilityTrack(plan.Providers), true, false),
            cases,
            []
        );

    /// <summary>A correctness scenario's case, its trial checked.</summary>
    private static CaseResult Checked(string provider, string status, string? reason) =>
        new(
            "checkpoint-depths",
            provider,
            "verify",
            1,
            status,
            reason,
            "PASS",
            "PASS",
            "COMPLETE",
            "NOT_MEASURED",
            [],
            ["histories/trial-checks.json"]
        );

    [Fact]
    public void A_run_stopped_before_its_first_trial_reports_its_ledger_checks_and_headlines_as_not_run()
    {
        var plan = Protocol.Plan("release", ["pg"], 1729, ["throughput"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        Finish(bundle, "INCONCLUSIVE", [CaseResult.NotApplicable("drain", "pg", "Interrupted before the first trial.")]);

        var report = Report.Markdown(bundle.DirectoryPath, BundleVerifier.Load(bundle.DirectoryPath));

        Assert.Contains("| Ledger checks | not run |", report);
        Assert.Contains("| Throughput | not run |", report);
    }

    private string Measured(params (double Rate, string Measurement, double P99)[] trials) => Measured(1729, trials);

    private string Measured(int seed, params (double Rate, string Measurement, double P99)[] trials) =>
        Measured(Protocol.Plan("quick", ["pg"], seed, ["three-steps"]), "PASS", trials);

    private string Measured(string runtime, params (double Rate, string Measurement, double P99)[] trials) =>
        Measured(Protocol.Plan("quick", ["pg"], 1729, ["three-steps"]), "PASS", runtime, trials);

    private string Measured(RunPlan plan, string status, params (double Rate, string Measurement, double P99)[] trials) =>
        Measured(plan, status, "test", trials);

    private string Measured(RunPlan plan, string status, string runtime, (double Rate, string Measurement, double P99)[] trials)
    {
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write(
            "environment.json",
            MachineKeys.ToDictionary(k => k, k => k == "runtime" ? runtime : "test"),
            VerifyJson.Default.DictionaryStringString
        );
        bundle.Write("histories/trial-checks.json", new[] { new Check("trial", "root", true, "") }, VerifyJson.Default.CheckArray);
        Finish(
            bundle,
            "INCONCLUSIVE",
            [
                .. trials.Select(t => new CaseResult(
                    "three-steps",
                    "pg",
                    "measure",
                    1,
                    status,
                    null,
                    "PASS",
                    "PASS",
                    "COMPLETE",
                    t.Measurement,
                    new()
                    {
                        ["offered_rate"] = new(t.Rate, "roots/second"),
                        ["primary_rate"] = new(t.Rate, "roots/second"),
                        ["primary_latency_p99"] = new(t.P99, "milliseconds"),
                    },
                    ["histories/trial-checks.json"]
                )),
            ]
        );
        return bundle.DirectoryPath;
    }

    [Fact]
    public void The_report_sets_the_drains_side_by_side_by_namespaces_and_workers()
    {
        var plan = Protocol.Plan("release", ["pg", "sqlite"], 1729, ["drain", "drain-one-worker", "drain-4-workers-4-namespaces"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write("histories/trial-checks.json", new[] { new Check("trial", "root", true, "") }, VerifyJson.Default.CheckArray);
        static CaseResult Drained(string id, double rate) =>
            Trial(id, "measure", "VALID", new() { ["db_steady_drain_rate"] = new(rate, "roots/s") });
        Finish(bundle, "FAIL", [Drained("drain", 120_000), Drained("drain-one-worker", 40_000)]);

        var report = Report.Markdown(bundle.DirectoryPath, BundleVerifier.Load(bundle.DirectoryPath));

        Assert.Contains(
            """
            | PostgreSQL | 1 worker | 4 workers | 8 workers |
            |---|---:|---:|---:|
            | 1 namespace | 40,000 jobs/s |  |  |
            | 2 namespaces |  |  | 120,000 jobs/s |
            | 4 namespaces |  | no drain qualified |  |
            """.ReplaceLineEndings("\n"),
            report
        );
        // SQLite drains on one worker in one namespace only, so it has nothing to set side by side.
        Assert.DoesNotContain("| SQLite | 1 worker", report);
    }

    [Fact]
    public void The_report_says_how_workers_learn_of_new_work()
    {
        var plan = Protocol.Plan("release", ["pg"], 1729, ["three-steps", "throughput"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write("histories/trial-checks.json", new[] { new Check("trial", "root", true, "") }, VerifyJson.Default.CheckArray);
        Finish(bundle, "FAIL", [Trial("three-steps", "measure", "VALID", new() { ["offered_rate"] = new(1000, "roots/second") })]);

        var report = Report.Markdown(bundle.DirectoryPath, BundleVerifier.Load(bundle.DirectoryPath));

        Assert.Contains("workers learn of new work: in process", report);
        Assert.Contains("workers learn of new work: by polling", report);
    }

    private EvidenceBundle Create()
    {
        var plan = Protocol.Plan("quick", ["sqlite"], 1729, ["checkpoint-depths"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        return bundle;
    }

    [Fact]
    public void The_report_names_an_external_server_by_its_description_and_else_by_its_host()
    {
        string Rendered(Dictionary<string, string> specs) => this.Rendered(Protocol.Plan("quick", ["pg"], 1729, ["three-steps"]), specs);

        var described = Rendered(
            new() { ["correctness_pg_server_host"] = "db.internal", ["correctness_pg_server_description"] = "a managed server, 4 GiB" }
        );
        var bare = Rendered(new() { ["pg_server_host"] = "db.internal" });
        var owned = Rendered(new() { ["pg_server_mode"] = "owned_container" });

        Assert.Contains("- PostgreSQL ran on an external server, a managed server, 4 GiB: its settings were read, not set", described);
        Assert.DoesNotContain("db.internal", described);
        Assert.Contains("- PostgreSQL ran on an external server, db.internal:", bare);
        Assert.DoesNotContain("external server", owned);
    }

    [Fact]
    public void The_report_names_the_suite_only_when_the_run_ran_its_scenarios_and_no_other()
    {
        var suite = Protocol.Plan("quick", ["pg"], 1729).Suite.Scenarios;
        string[] names = [.. suite.Skip(1), "drain"];

        Assert.Contains("- Command: `acta-verify quick --db pg`.\n", Rendered(Protocol.Plan("quick", ["pg"], 1729), []));
        Assert.Contains(
            $"- Command: `acta-verify run {string.Join(' ', names)} --suite quick --db pg`.\n",
            Rendered(Protocol.Plan("quick", ["pg"], 1729, names), [])
        );
    }

    [Theory]
    [InlineData("pg,mssql,sqlite", "all")]
    [InlineData("sqlite,pg,mssql", "sqlite,pg,mssql")]
    [InlineData("mssql,pg", "mssql,pg")]
    public void The_report_names_the_databases_in_the_order_they_ran(string providers, string named) =>
        Assert.Contains(
            $"- Command: `acta-verify quick --db {named}`.\n",
            Rendered(Protocol.Plan("quick", providers.Split(','), 1729), [])
        );

    [Fact]
    public void The_report_says_when_the_command_named_the_compose_servers()
    {
        var plan = Protocol.Plan("quick", ["pg"], 1729) with { UseComposeServers = true };

        Assert.Contains("- Command: `acta-verify quick --db pg --use-compose-servers`.\n", Rendered(plan, []));
    }

    [Fact]
    public void The_report_says_when_the_command_ran_on_an_external_server()
    {
        var plan = Protocol.OnExternalServer(Protocol.Plan("quick", ["pg"], 1729));

        Assert.Contains("- Command: `acta-verify quick --db pg`, with `ACTA_VERIFY_PG` set.\n", Rendered(plan, []));
    }

    /// <summary>The report of a finished run of <paramref name="plan"/> whose environment record holds <paramref name="specs"/>.</summary>
    private string Rendered(RunPlan plan, Dictionary<string, string> specs)
    {
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.Write("environment.json", specs, VerifyJson.Default.DictionaryStringString);
        Finish(bundle, "FAIL", []);
        return Report.Markdown(bundle.DirectoryPath, BundleVerifier.Load(bundle.DirectoryPath));
    }

    private static void Finish(EvidenceBundle bundle, string status, IReadOnlyList<CaseResult> cases, bool harnessError = false)
    {
        var planPath = bundle.Resolve("resolved-plan.json");
        var plan = JsonSerializer.Deserialize(File.ReadAllText(planPath), VerifyJson.Default.RunPlan)!;
        bundle.Finish(
            new(
                "acta-verify.result/1",
                plan.RunId,
                "real_execution",
                status,
                new(
                    plan.ProtocolId,
                    plan.ProtocolSha256,
                    EvidenceBundle.FileHash(planPath),
                    new string('0', 40),
                    true,
                    [],
                    "environment.json"
                ),
                new(plan.Providers, [], []),
                new(cases.Count, 0, 0, 0),
                new(Protocol.DurabilityTrack(plan.Providers), true, false),
                cases,
                [],
                harnessError
            )
        );
    }

    [Fact]
    public void The_same_command_resumes_the_newest_unfinished_run_with_its_plan()
    {
        var plan = Protocol.Plan("release", ["sqlite", "pg"], 1729, ["throughput"]);
        string Bundle(RunPlan p, bool finished)
        {
            var bundle = new EvidenceBundle(_root, p.RunId);
            bundle.Write("resolved-plan.json", p, VerifyJson.Default.RunPlan);
            if (finished)
            {
                File.WriteAllText(bundle.Resolve("result.json"), "{}");
            }
            return p.RunId;
        }
        Bundle(Protocol.Plan("release", ["sqlite", "pg"], 1729, ["throughput"]), finished: true);
        var unfinished = Bundle(Protocol.Plan("release", ["sqlite", "pg"], 1729, ["throughput"]), finished: false);
        Bundle(Protocol.Plan("release", ["sqlite"], 1729, ["throughput"]), finished: false);

        Assert.Equal(unfinished, RunResume.Find(_root, plan));
        Assert.Null(RunResume.Find(_root, Protocol.Plan("release", ["pg"], 1729, ["throughput"])));
    }

    [Fact]
    public void A_cancelled_run_resumes_and_a_finished_one_does_not()
    {
        var plan = Protocol.Plan("release", ["pg"], 1729, ["throughput"]);
        var passed = new EvidenceBundle(_root, plan.RunId);
        passed.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        File.WriteAllText(passed.Resolve("result.json"), "{\"status\":\"PASS\"}");
        Assert.Null(RunResume.Find(_root, plan));

        File.WriteAllText(passed.Resolve("result.json"), "{\"status\":\"ABORTED\"}");
        File.WriteAllText(passed.Resolve("report.md"), "# ABORTED");
        Assert.Equal(plan.RunId, RunResume.Find(_root, plan));
        RunResume.Reopen(passed.DirectoryPath);
        Assert.False(File.Exists(passed.Resolve("result.json")));
        Assert.False(File.Exists(passed.Resolve("report.md")));
    }

    [Fact]
    public void A_partial_set_of_harness_checks_and_a_cut_journal_line_are_not_kept()
    {
        var plan = Protocol.Plan("release", ["sqlite"], 1729, ["throughput"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        bundle.AppendCase(HarnessControls.Run(plan, bundle)[0]);
        bundle.AppendCase(new("throughput", "sqlite", "verify", 1, "PASS", null, "PASS", "PASS", "COMPLETE", "NOT_MEASURED", [], []));
        File.WriteAllLines(bundle.Resolve("faults.jsonl"), ["{\"provider\":\"sqlite\",\"case_id\":\"throughput\"}", "{\"provider\":\"sql"]);
        RunResume.MarkFinished(bundle, RunResume.Unit("performance", "sqlite"), complete: true, settingsVerified: true, wallSeconds: 1);

        var kept = RunResume.Load(bundle, plan);

        Assert.DoesNotContain(kept.Results, r => r.Provider == "harness");
        Assert.Contains(kept.Results, r => r.Provider == "sqlite");
        Assert.Equal(["{\"provider\":\"sqlite\",\"case_id\":\"throughput\"}"], File.ReadAllLines(bundle.Resolve("faults.jsonl")));
    }

    [Fact]
    public void A_resume_keeps_the_units_that_finished_and_removes_every_trace_of_the_rest()
    {
        var plan = Protocol.Plan("release", ["sqlite", "pg"], 1729, ["throughput", "checkpoint-depths"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        foreach (var row in HarnessControls.Run(plan, bundle))
        {
            bundle.AppendCase(row);
        }
        foreach (var provider in plan.Providers)
        {
            foreach (var id in new[] { "throughput", "checkpoint-depths" })
            {
                bundle.AppendCase(new(id, provider, "verify", 1, "PASS", null, "PASS", "PASS", "COMPLETE", "NOT_MEASURED", [], []));
                File.WriteAllText(bundle.Resolve($"histories/{provider}-{id}-verify-1-0-checks.json"), "{}");
            }
        }
        File.AppendAllText(bundle.Resolve("cases.jsonl"), "{\"cut\":");
        File.WriteAllLines(
            bundle.Resolve("faults.jsonl"),
            ["{\"provider\":\"pg\",\"case_id\":\"throughput\"}", "{\"provider\":\"pg\",\"case_id\":\"checkpoint-depths\"}"]
        );
        File.WriteAllLines(
            bundle.Resolve("metrics.jsonl"),
            ["{\"Component\":\"pg-throughput-measure-1-10000/worker\"}", "{\"Component\":\"pg-checkpoint-depths-verify-1-0/worker\"}"]
        );
        Directory.CreateDirectory(bundle.Resolve("repro/state/pg-performance"));
        Directory.CreateDirectory(bundle.Resolve("repro/state/pg-correctness"));
        // PostgreSQL's correctness unit was interrupted; everything else finished.
        foreach (var unit in new[] { "sqlite-performance", "sqlite-correctness", "pg-performance" })
        {
            RunResume.MarkFinished(bundle, unit, complete: true, settingsVerified: true, wallSeconds: 60);
        }

        var kept = RunResume.Load(bundle, plan);

        Assert.Equal(["sqlite-performance", "sqlite-correctness", "pg-performance"], kept.Finished);
        Assert.Equal(180, kept.WallSeconds);
        Assert.Contains(kept.Results, r => r is { Provider: "pg", Id: "throughput" });
        Assert.DoesNotContain(kept.Results, r => r is { Provider: "pg", Id: "checkpoint-depths" });
        Assert.Contains(kept.Results, r => r is { Provider: "sqlite", Id: "checkpoint-depths" });
        Assert.Contains(kept.Results, r => r.Provider == "harness");
        Assert.Equal(kept.Results.Count, File.ReadAllLines(bundle.Resolve("cases.jsonl")).Length);
        Assert.Equal(["{\"provider\":\"pg\",\"case_id\":\"throughput\"}"], File.ReadAllLines(bundle.Resolve("faults.jsonl")));
        Assert.Equal(["{\"Component\":\"pg-throughput-measure-1-10000/worker\"}"], File.ReadAllLines(bundle.Resolve("metrics.jsonl")));
        Assert.True(File.Exists(bundle.Resolve("histories/pg-throughput-verify-1-0-checks.json")));
        Assert.False(File.Exists(bundle.Resolve("histories/pg-checkpoint-depths-verify-1-0-checks.json")));
        Assert.True(Directory.Exists(bundle.Resolve("repro/state/pg-performance")));
        Assert.False(Directory.Exists(bundle.Resolve("repro/state/pg-correctness")));
    }

    [Fact]
    public void Resume_distinguishes_a_provider_prefix_from_its_cluster_name()
    {
        var plan = Protocol.Plan("check", ["cockroach", "cockroach-cluster"], 1729, ["node-stop", "checkpoint-depths"]);
        var bundle = new EvidenceBundle(_root, plan.RunId);
        bundle.Write("resolved-plan.json", plan, VerifyJson.Default.RunPlan);
        foreach (var row in HarnessControls.Run(plan, bundle))
        {
            bundle.AppendCase(row);
        }
        File.WriteAllText(bundle.Resolve("histories/cockroach-checkpoint-depths-verify-1-checks.json"), "{}");
        File.WriteAllText(bundle.Resolve("histories/cockroach-cluster-node-stop-fault-1-checks.json"), "{}");
        File.WriteAllLines(
            bundle.Resolve("metrics.jsonl"),
            [
                "{\"Component\":\"cockroach-checkpoint-depths-verify-1/worker\"}",
                "{\"Component\":\"cockroach-cluster-node-stop-fault-1/worker\"}",
            ]
        );
        Directory.CreateDirectory(bundle.Resolve("repro/state/cockroach-correctness"));
        Directory.CreateDirectory(bundle.Resolve("repro/state/cockroach-cluster-correctness"));
        RunResume.MarkFinished(bundle, "cockroach-correctness", complete: true, settingsVerified: true, wallSeconds: 10);

        var kept = RunResume.Load(bundle, plan);

        Assert.Equal(["cockroach-correctness"], kept.Finished);
        Assert.True(File.Exists(bundle.Resolve("histories/cockroach-checkpoint-depths-verify-1-checks.json")));
        Assert.False(File.Exists(bundle.Resolve("histories/cockroach-cluster-node-stop-fault-1-checks.json")));
        Assert.Equal(
            ["{\"Component\":\"cockroach-checkpoint-depths-verify-1/worker\"}"],
            File.ReadAllLines(bundle.Resolve("metrics.jsonl"))
        );
        Assert.True(Directory.Exists(bundle.Resolve("repro/state/cockroach-correctness")));
        Assert.False(Directory.Exists(bundle.Resolve("repro/state/cockroach-cluster-correctness")));
    }

    [Fact]
    public async Task Compare_accepts_a_shared_provider_across_single_node_and_mixed_cluster_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var single = Measured(Protocol.Plan("quick", ["pg"], 1729, ["three-steps"]), "PASS", (50, "VALID", 900));
        var mixed = Measured(Protocol.Plan("quick", ["pg", "cockroach-cluster"], 1729, ["three-steps"]), "PASS", (50, "VALID", 900));
        Assert.Equal(0, await VerifyCommand.RunAsync(["compare", single, mixed], ct));
        var report = File.ReadAllText(Path.Combine(mixed, "compare.md"));
        Assert.Contains("CockroachDB (3-node)", report, StringComparison.Ordinal);
        Assert.Contains("no regression", report, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        var target = Path.GetFullPath(_root);
        var parent = Path.GetDirectoryName(target);
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (
            !string.Equals(
                parent,
                temporaryRoot,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
            ) || !Path.GetFileName(target).StartsWith("acta-verify-tests-", StringComparison.Ordinal)
        )
        {
            return; // Refuse cleanup outside the owned test directory.
        }
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
