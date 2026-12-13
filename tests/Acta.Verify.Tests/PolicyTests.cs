using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.Verify;
using Xunit;

namespace Acta.Verify.Tests;

public sealed class PolicyTests
{
    private static readonly RunPlan Release = Protocol.Plan("release", ["pg"], 1729, ["throughput"]);
    private static readonly int[] Rates = Release.Scenario("throughput").Rates["pg"];

    [Fact]
    public void Every_suite_plans_every_database_and_release_runs_every_written_scenario()
    {
        foreach (var name in ScenarioFiles.SuiteNames())
        {
            var plan = Protocol.Plan(name, Protocol.AllProviders, 1729);
            Protocol.Validate(plan);
            Assert.NotEmpty(plan.Scenarios);
        }
        // `competitive-parity` is a standalone informational profile excluded from `--suite release`.
        Assert.Equal(
            ScenarioFiles.All(null).Select(s => s.Id).Where(id => id != "competitive-parity").Order(StringComparer.Ordinal),
            Protocol.Plan("release", ["pg"], 1729).Scenarios.Select(s => s.Id).Order(StringComparer.Ordinal)
        );
        foreach (var name in ScenarioFiles.SuiteNames())
        {
            var distributed = Protocol.Plan(name, ["cockroach", "yugabyte", "cockroach-cluster", "yugabyte-cluster"], 1729);
            Protocol.Validate(distributed);
            Assert.NotEmpty(distributed.Scenarios);
        }
        var checkDistributed = Protocol.Plan("check", ["cockroach", "yugabyte", "cockroach-cluster", "yugabyte-cluster"], 1729);
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("drain-16-workers"), "cockroach"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("drain-16-workers"), "yugabyte"));
        Assert.Null(ScenarioRunner.Unwritten(checkDistributed.Scenario("node-stop"), "cockroach-cluster"));
        Assert.Null(ScenarioRunner.Unwritten(checkDistributed.Scenario("node-stop"), "yugabyte-cluster"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("node-stop"), "pg"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("node-stop"), "cockroach"));
        Assert.Null(ScenarioRunner.Unwritten(checkDistributed.Scenario("cross-node-stamps"), "cockroach-cluster"));
        Assert.Null(ScenarioRunner.Unwritten(checkDistributed.Scenario("cross-node-stamps"), "yugabyte-cluster"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("cross-node-stamps"), "pg"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("cross-node-stamps"), "cockroach"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("cross-node-stamps"), "yugabyte"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("database-crash"), "cockroach-cluster"));
        Assert.NotNull(ScenarioRunner.Unwritten(checkDistributed.Scenario("database-crash"), "yugabyte-cluster"));
        Assert.Throws<ArgumentException>(() => Protocol.Plan("quick", ["pg", "pg"], 1729));
        Assert.Throws<ArgumentException>(() => Protocol.Plan("quick", ["pg", ""], 1729));
    }

    [Fact]
    public void A_field_its_runner_does_not_read_fails_the_load()
    {
        foreach (var (scenario, field) in new[] { ("throughput", "bogus"), ("checkpoint-depths", "workers"), ("throughput", "jobs") })
        {
            var suite = ScenarioFiles.Suite("check") with
            {
                Overrides = new Dictionary<string, JsonObject> { [scenario] = new() { [field] = 1 } },
            };
            Assert.Throws<InvalidOperationException>(() => ScenarioFiles.All(suite));
        }
    }

    [Fact]
    public void A_setting_its_runner_does_not_read_fails_the_plan()
    {
        var scenario = Release.Scenario("throughput") with
        {
            Settings = new Dictionary<string, JsonElement> { ["bogus"] = JsonElement.Parse("1") },
        };
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(scenario));
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(scenario with { Runner = "nonesuch" }));
        var three = Release.Scenario("throughput") with { Namespaces = new Dictionary<string, int> { ["pg"] = 3 } };
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(three));
        var missingWorkers = Release.Scenario("throughput") with { Workers = new Dictionary<string, int> { ["pg"] = 4 } };
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(missingWorkers));
        var emptyRates = Release.Scenario("throughput") with { Rates = new Dictionary<string, int[]> { ["pg"] = [] } };
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(emptyRates));
        var unwrittenChaos = Protocol.Plan("release", ["cockroach"], 1729, ["chaos"]).Scenario("chaos") with
        {
            Jobs = new Dictionary<string, int>(),
        };
        Assert.NotNull(ScenarioRunner.Unwritten(unwrittenChaos, "cockroach"));
        var overload = Protocol.Plan("release", ["pg"], 1729, ["overload-then-recover"]).Scenario("overload-then-recover");
        Assert.Null(overload.SettingOrNull("overload_rate", "cockroach"));
        var incompleteOverload = overload with { Rates = new Dictionary<string, int[]> { ["cockroach"] = [100] } };
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(incompleteOverload));
        var zeroWorkers = Release.Scenario("throughput") with
        {
            Workers = new Dictionary<string, int>(Release.Scenario("throughput").Workers) { ["pg"] = 0 },
        };
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(zeroWorkers));
        var nodeStop = Protocol.Plan("check", ["cockroach-cluster"], 1729, ["node-stop"]).Scenario("node-stop");
        ScenarioRunner.Validate(nodeStop with { Namespaces = new Dictionary<string, int>() });
        Assert.Throws<InvalidOperationException>(() =>
            ScenarioRunner.Validate(nodeStop with { Settings = new Dictionary<string, JsonElement>() })
        );
        Assert.Throws<InvalidOperationException>(() =>
            ScenarioRunner.Validate(
                nodeStop with
                {
                    Jobs = new Dictionary<string, int> { ["cockroach"] = 160 },
                    Workers = new Dictionary<string, int> { ["cockroach"] = 6 },
                    Skip = new Dictionary<string, string>(),
                }
            )
        );
        Assert.Throws<InvalidOperationException>(() =>
            ScenarioRunner.Validate(
                nodeStop with
                {
                    Workers = new Dictionary<string, int> { ["cockroach-cluster"] = 0, ["yugabyte-cluster"] = 6 },
                }
            )
        );
        var stamps = Protocol.Plan("check", ["cockroach-cluster"], 1729, ["cross-node-stamps"]).Scenario("cross-node-stamps");
        ScenarioRunner.Validate(stamps with { Workers = new Dictionary<string, int>(), Namespaces = new Dictionary<string, int>() });
        ScenarioRunner.Validate(
            stamps with
            {
                Jobs = new Dictionary<string, int> { ["cockroach-cluster"] = 3, ["yugabyte-cluster"] = 3 },
            }
        );
        Assert.False(ScenarioRunner.Reads("cross-node-stamps", "workers"));
        Assert.False(ScenarioRunner.Reads("cross-node-stamps", "settings"));
        Assert.Throws<InvalidOperationException>(() =>
            ScenarioRunner.Validate(
                stamps with
                {
                    Jobs = new Dictionary<string, int> { ["cockroach"] = 60 },
                    Skip = new Dictionary<string, string>(),
                }
            )
        );
        Assert.Throws<InvalidOperationException>(() =>
            ScenarioRunner.Validate(
                stamps with
                {
                    Jobs = new Dictionary<string, int> { ["cockroach-cluster"] = 2, ["yugabyte-cluster"] = 60 },
                }
            )
        );
    }

    [Fact]
    public void Cross_node_stamp_observations_order_timestamps_alert_tiebreakers_and_event_ids()
    {
        Assert.Equal((3, 0), CrossNodeStampCase.SplitCounts(3));
        Assert.Equal((4, 0), CrossNodeStampCase.SplitCounts(4));
        Assert.Equal((5, 0), CrossNodeStampCase.SplitCounts(5));
        Assert.Equal((3, 3), CrossNodeStampCase.SplitCounts(6));
        Assert.Equal((30, 30), CrossNodeStampCase.SplitCounts(60));
        Assert.Equal(5.0, CrossNodeStampCase.Median([1.0, 5.0, 9.0]));
        Assert.Equal(4.0, CrossNodeStampCase.Median([1.0, 3.0, 5.0, 9.0]));

        var t0 = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        Dictionary<int, int> nodes = new()
        {
            [10] = 1,
            [20] = 2,
            [30] = 3,
        };
        Dictionary<string, string> phases = new(StringComparer.Ordinal)
        {
            ["mono"] = "sequential",
            ["tie"] = "concurrent",
            ["backstep"] = "concurrent",
            ["unknown-worker"] = "sequential",
        };
        List<CrossNodeStampCase.EventStampRow> rows =
        [
            // Monotonic timestamp with inverted event_id (node 2 -> node 1)
            new(1, "mono", 200, 9, 1, 20, t0),
            new(1, "mono", 50, 11, 2, 10, t0.AddMilliseconds(25)),
            // Equal timestamp: execution_number 1 < 2 preserves alert order even with inverted event_id
            new(2, "tie", 300, 9, 1, 30, t0),
            new(2, "tie", 10, 11, 2, 10, t0),
            // Backstep timestamp: alert order fails even with growing event_id
            new(3, "backstep", 10, 9, 1, 10, t0.AddMilliseconds(15)),
            new(3, "backstep", 200, 11, 2, 20, t0),
            // Missing attempt 2 -> omitted from paired observations
            new(4, "incomplete", 400, 9, 1, 10, t0),
            // Unknown worker id -> attributed to node 0
            new(5, "unknown-worker", 500, 9, 1, 99, t0),
            new(5, "unknown-worker", 501, 11, 2, 20, t0.AddMilliseconds(5)),
        ];

        var observations = CrossNodeStampCase.BuildObservations(rows, nodes, phases);
        Assert.Equal(4, observations.Length);

        var mono = Assert.Single(observations, o => o.Key == "mono");
        Assert.Equal(2, mono.FailNode);
        Assert.Equal(1, mono.SucceedNode);
        Assert.Equal(25.0, mono.StampDeltaMs);
        Assert.True(mono.AlertOrderPreserved);
        Assert.True(mono.EventIdInverted);

        var tie = Assert.Single(observations, o => o.Key == "tie");
        Assert.Equal(0.0, tie.StampDeltaMs);
        Assert.True(tie.AlertOrderPreserved);
        Assert.True(tie.EventIdInverted);

        var backstep = Assert.Single(observations, o => o.Key == "backstep");
        Assert.Equal(-15.0, backstep.StampDeltaMs);
        Assert.False(backstep.AlertOrderPreserved);
        Assert.False(backstep.EventIdInverted);

        var unknown = Assert.Single(observations, o => o.Key == "unknown-worker");
        Assert.Equal(0, unknown.FailNode);
        Assert.Equal(2, unknown.SucceedNode);

        // Source-generated JSON round-trip for NativeAOT evidence serialization.
        var json = JsonSerializer.Serialize(observations, VerifyJson.Default.CrossNodeStampObservationArray);
        var roundTrip = JsonSerializer.Deserialize(json, VerifyJson.Default.CrossNodeStampObservationArray);
        Assert.Equal(observations, roundTrip);

        // CoveragePolicy requires a recorded result on cluster providers and accepts NotApplicable on single-node providers.
        var clusterPlan = Protocol.Plan("check", ["cockroach-cluster", "pg"], 1729, ["cross-node-stamps"]);
        Assert.Single(CoveragePolicy.Missing(clusterPlan, "cockroach-cluster", []));
        Assert.Empty(
            CoveragePolicy.Missing(
                clusterPlan,
                "cockroach-cluster",
                [
                    new(
                        "cross-node-stamps",
                        "cockroach-cluster",
                        "verify",
                        1,
                        "PASS",
                        null,
                        "PASS",
                        "PASS",
                        "COMPLETE",
                        "NOT_MEASURED",
                        [],
                        []
                    ),
                ]
            )
        );
        Assert.Empty(CoveragePolicy.Missing(clusterPlan, "pg", [CaseResult.NotApplicable("cross-node-stamps", "pg", "skipped")]));
    }

    [Fact]
    public void Interrupted_unwritten_scenarios_do_not_crash_coverage_reconciliation()
    {
        var plan = Protocol.Plan("quick", ["cockroach"], 1729, ["enqueue-one-per-call", "throughput"]);
        var gaps = CoveragePolicy.Missing(
            plan,
            "cockroach",
            [
                CaseResult.Incomplete("enqueue-one-per-call", "cockroach", "verify", "Provider setup failed."),
                CaseResult.Incomplete("throughput", "cockroach", "verify", "Provider setup failed."),
            ]
        );
        Assert.DoesNotContain(gaps, g => g.Id == "enqueue-one-per-call");
    }

    [Fact]
    public void Schema_upgrade_runs_on_every_database_and_skip_reason_and_default_calls_resolve()
    {
        var plan = Protocol.Plan("release", Protocol.AllProviders, 1729, ["schema-upgrade", "three-steps"]);
        Assert.All(Protocol.AllProviders, p => Assert.Null(ScenarioRunner.Unwritten(plan.Scenario("schema-upgrade"), p)));
        var skipped = plan.Scenario("schema-upgrade") with
        {
            Skip = Protocol.AllProviders.ToDictionary(p => p, _ => "skipped everywhere", StringComparer.Ordinal),
        };
        Assert.All(Protocol.AllProviders, p => Assert.Equal("skipped everywhere", ScenarioRunner.Unwritten(skipped, p)));
        Assert.Equal(
            plan.Policy("measurement", "producer_calls", "sqlite"),
            ScenarioRunner.Calls(plan, plan.Scenario("three-steps"), "sqlite")
        );
    }

    [Fact]
    public void A_suite_override_replaces_a_field_for_every_database_or_per_database()
    {
        var check = Protocol.Plan("check", Protocol.AllProviders, 1729);
        Assert.All(Protocol.AllProviders, p =>
            Assert.Equal([0, 1000, 10000], check.Scenario("retained-history").SettingList("populations", p))
        );
        Assert.Equal(10000, check.Scenario("chaos").Jobs["mssql"]);
        Assert.Equal(8, check.Scenario("chaos").Workers["pg"]);
        Assert.Equal(3, check.Scenario("chaos").Workers["sqlite"]);
        Assert.Null(check.Scenario("chaos").Executors);
        Assert.Equal(1_000_000, Protocol.Plan("release", ["pg"], 1729).Scenario("chaos").Jobs["pg"]);
        Assert.Equal([1000], Protocol.Plan("quick", ["pg"], 1729).Scenario("throughput").Rates["pg"]);
    }

    [Fact]
    public void A_plan_validates_only_as_its_build_plans_it_and_round_trips_for_replay()
    {
        var plan = Protocol.Plan("release", Protocol.AllProviders, 1729);
        Protocol.Validate(plan);
        Assert.Equal(3, plan.MeasurementVersion);
        Protocol.Validate(
            JsonSerializer.Deserialize(JsonSerializer.Serialize(plan, VerifyJson.Default.RunPlan), VerifyJson.Default.RunPlan)!
        );
        Assert.Throws<ArgumentException>(() =>
            Protocol.Validate(plan with { Scenarios = [.. plan.Scenarios.Select(s => s.Id == "throughput" ? s with { P99Ms = 1e9 } : s)] })
        );
        Assert.Throws<ArgumentException>(() => Protocol.Validate(plan with { Suite = plan.Suite with { ConfirmSeconds = 1 } }));
        var constants = JsonNode.Parse(plan.Constants.GetRawText())!;
        constants["capacity"]!["max_generator_missed_fraction_for_valid_capacity"] = 1;
        Assert.Throws<ArgumentException>(() => Protocol.Validate(plan with { Constants = JsonElement.Parse(constants.ToJsonString()) }));
    }

    [Fact]
    public void A_ladder_that_climbs_to_its_first_miss_in_every_pass_and_confirms_is_complete()
    {
        Assert.Empty(CoveragePolicy.Missing(Release, "pg", [.. Climb(Release, held: 2), Trial(Release, "confirm", 1, Rates[1])]));
    }

    [Fact]
    public void Holding_every_written_rate_ends_the_ladder_without_a_miss()
    {
        Assert.Empty(
            CoveragePolicy.Missing(Release, "pg", [.. Climb(Release, held: Rates.Length), Trial(Release, "confirm", 1, Rates[^1])])
        );
    }

    [Fact]
    public void A_pass_that_stops_before_its_first_miss_leaves_a_gap()
    {
        var rows = Climb(Release, held: 2).Where(r => Offered(r) != Rates[2]).Append(Trial(Release, "confirm", 1, Rates[1]));
        var gap = Assert.Single(CoveragePolicy.Missing(Release, "pg", rows));
        Assert.Equal($"Pass 1 has no result at {Rates[2]}/s.", gap.Reason);
        Assert.Equal("INCONCLUSIVE", gap.Status);
    }

    [Fact]
    public void Missing_the_floor_fails_only_where_the_suite_gates_on_measurement()
    {
        CaseResult[] missed = [Trial(Release, "measure", 1, Rates[0], "UNSTABLE"), Trial(Release, "confirm", 1, Rates[0], "UNSTABLE")];
        var gaps = CoveragePolicy.Missing(Release, "pg", missed);
        Assert.Contains(gaps, g => g.Status == "FAIL");
        Assert.Equal("FAIL", Verdicts.Overall([.. missed, .. gaps], false, true));

        var check = Protocol.Plan("check", ["pg"], 1729, ["throughput"]);
        var floor = check.Scenario("throughput").Rates["pg"][0];
        CaseResult[] slow =
        [
            .. Enumerable
                .Range(1, ScenarioRunner.Passes(check, check.Scenario("throughput")))
                .Select(p => Trial(check, "measure", p, floor, "UNSTABLE")),
        ];
        var informational = CoveragePolicy.Missing(check, "pg", slow);
        Assert.All(informational, g => Assert.Equal("NOT_APPLICABLE", g.Status));
        Assert.Equal("PASS", Verdicts.Overall([.. slow, .. informational], false, true));
    }

    [Fact]
    public void A_missed_floor_is_decided_by_its_confirmation()
    {
        var floor = Trial(Release, "measure", 1, Rates[0], "UNSTABLE");
        Assert.Empty(CoveragePolicy.Missing(Release, "pg", [floor, Trial(Release, "confirm", 1, Rates[0])]));
        var gap = Assert.Single(CoveragePolicy.Missing(Release, "pg", [floor]));
        Assert.Equal("INCONCLUSIVE", gap.Status);
        Assert.Equal($"The confirmation of the missed floor of {Rates[0]}/s has no result.", gap.Reason);
    }

    [Fact]
    public void A_harness_error_at_the_floor_is_incomplete_not_a_miss()
    {
        CaseResult[] late = [.. Enumerable.Range(1, 3).Select(p => Trial(Release, "measure", p, Rates[0], "GENERATOR_LIMITED"))];
        var gaps = CoveragePolicy.Missing(Release, "pg", late);
        Assert.NotEmpty(gaps);
        Assert.All(gaps, g => Assert.Equal("INCONCLUSIVE", g.Status));
    }

    [Fact]
    public void A_harness_error_above_the_floor_stops_the_ladder_short_and_leaves_a_gap()
    {
        CaseResult[] rows =
        [
            .. Climb(Release, held: 2).Where(r => !(r.Repetition == 1 && Offered(r) == Rates[2])),
            Trial(Release, "measure", 1, Rates[2], "GENERATOR_LIMITED"),
            Trial(Release, "confirm", 1, Rates[1]),
        ];
        var gap = Assert.Single(CoveragePolicy.Missing(Release, "pg", rows));
        Assert.Equal($"Pass 1 stopped on a harness error at {Rates[2]}/s.", gap.Reason);
    }

    [Fact]
    public void A_rate_some_pass_never_reached_is_not_summarized_as_held()
    {
        // Pass 1 misses the second rate, so passes 2 and 3 alone hold the third.
        CaseResult[] rows =
        [
            Trial(Release, "measure", 1, Rates[0]),
            Trial(Release, "measure", 1, Rates[1], "UNSTABLE"),
            .. Enumerable.Range(2, 2).SelectMany(p => Rates.Take(3).Select(r => Trial(Release, "measure", p, r))),
        ];
        var summary = PerformanceSummary.Create(Release with { Suite = Release.Suite with { HeadlinePasses = 3 } }, rows);
        Assert.True(summary.Single(s => s.OfferedRate == Rates[0]).Held);
        Assert.False(summary.Single(s => s.OfferedRate == Rates[2]).Held);
    }

    [Fact]
    public void A_headline_owes_a_confirmation_that_may_step_down_once()
    {
        var climbed = Climb(Release, held: 3);
        Assert.Contains(CoveragePolicy.Missing(Release, "pg", climbed), g => g.Reason!.Contains("confirmation", StringComparison.Ordinal));
        Assert.Empty(
            CoveragePolicy.Missing(
                Release,
                "pg",
                [.. climbed, Trial(Release, "confirm", 1, Rates[2], "UNSTABLE"), Trial(Release, "confirm", 1, Rates[1])]
            )
        );
        Assert.Contains(
            CoveragePolicy.Missing(
                Release,
                "pg",
                [.. climbed, Trial(Release, "confirm", 1, Rates[2], "UNSTABLE"), Trial(Release, "confirm", 1, Rates[1], "UNSTABLE")]
            ),
            g => g.Reason!.Contains("Neither confirmation", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void Release_climbs_its_headline_ladders_alone()
    {
        var release = Protocol.Plan("release", ["pg"], 1729, ["throughput", "hundred-steps"]);
        var steps = release.Scenario("hundred-steps");
        Assert.Equal(Rates, ScenarioRunner.LadderRates(release, release.Scenario("throughput"), "pg"));
        Assert.Equal(steps.Rates["pg"][..1], ScenarioRunner.LadderRates(release, steps, "pg"));
        var ab = Protocol.Plan("ab", ["pg"], 1729, ["hundred-steps"]);
        Assert.Equal(steps.Rates["pg"], ScenarioRunner.LadderRates(ab, ab.Scenario("hundred-steps"), "pg"));
    }

    [Fact]
    public void Quick_owes_each_ladder_its_first_rate_only()
    {
        var quick = Protocol.Plan("quick", ["pg"], 1729, ["throughput"]);
        Assert.Empty(CoveragePolicy.Missing(quick, "pg", [Trial(quick, "measure", 1, quick.Scenario("throughput").Rates["pg"][0])]));
    }

    [Fact]
    public void A_trial_that_ran_another_topology_than_its_file_leaves_a_gap()
    {
        CaseResult[] rows = [.. Climb(Release, held: 2), Trial(Release, "confirm", 1, Rates[1])];
        rows[0].Metrics["worker_processes"] = new(1, "processes");
        Assert.Contains(CoveragePolicy.Missing(Release, "pg", rows), g => g.Reason!.Contains("1 workers, not 4", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_fault_repetition_owes_a_result()
    {
        var plan = Protocol.Plan("release", ["pg"], 1729, ["kill-busy-worker"]);
        var gaps = CoveragePolicy.Missing(plan, "pg", [Passed("kill-busy-worker", "fault", 1)]);
        Assert.Equal(plan.Suite.FaultRepetitions - 1, gaps.Length);
        Assert.Equal("Repetition 2 has no result.", gaps[0].Reason);
    }

    [Fact]
    public void A_scenario_that_did_not_run_passes_coverage_only_with_a_written_skip()
    {
        var plan = Protocol.Plan("check", ["sqlite"], 1729, ["database-crash", "checkpoint-depths"]);
        var gaps = CoveragePolicy.Missing(
            plan,
            "sqlite",
            [
                CaseResult.NotApplicable("database-crash", "sqlite", "skipped"),
                CaseResult.NotApplicable("checkpoint-depths", "sqlite", "skipped"),
            ]
        );
        Assert.Equal("checkpoint-depths", Assert.Single(gaps).Id);
    }

    [Fact]
    public void Every_runnable_how_to_has_one_entry_awaiting_lines_or_saying_why_it_is_not_run()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Acta.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repository root above the test binaries.");
        }
        var learn = Path.Combine(root, "learn");
        var entries = LearnRuns.Load(learn);
        Assert.Equal(LearnRuns.HowTos(learn).Keys, entries.Keys.Order(StringComparer.Ordinal));
        Assert.All(entries.Values, entry => Assert.True(entry.Lines.Length > 0 || entry.Skip is not null));
    }

    [Fact]
    public void Chaos_owes_its_written_busy_kills_with_reclaim_over_every_job()
    {
        var plan = Protocol.Plan("release", ["pg"], 1729, ["chaos"]);
        var kills = plan.Scenario("chaos").Setting("busy_kills", "pg");
        var chaos = Passed("chaos", "fault", 0);
        chaos.Metrics["observed_busy_kills"] = new(kills, "kills");
        chaos.Metrics["kills_with_reclaim"] = new(kills, "kills");
        chaos.Metrics["acknowledged_roots"] = new(plan.Scenario("chaos").Jobs["pg"], "roots");
        Assert.Empty(CoveragePolicy.Missing(plan, "pg", [chaos]));
        chaos.Metrics["kills_with_reclaim"] = new(kills - 1, "kills");
        Assert.Single(CoveragePolicy.Missing(plan, "pg", [chaos]));
    }

    [Theory]
    [InlineData("PASS", "VALID", "held")]
    [InlineData("PASS", "UNSTABLE", "missed")]
    [InlineData("PASS", "OBSERVER_LIMITED", "missed")]
    [InlineData("PASS", "GENERATOR_LIMITED", "harness error")]
    [InlineData("PASS", "UNAVAILABLE", "harness error")]
    [InlineData("INCONCLUSIVE", "VALID", "harness error")]
    [InlineData("FAIL", "VALID", "failed")]
    public void A_trial_names_what_it_says_about_its_rate(string status, string measurement, string outcome)
    {
        Assert.Equal(outcome, Verdicts.RateOutcome(Trial(Release, "measure", 1, Rates[0], measurement) with { Status = status }));
    }

    [Fact]
    public void A_control_no_handler_knows_fails_the_load()
    {
        var suite = ScenarioFiles.Suite("check") with
        {
            Overrides = new Dictionary<string, JsonObject>
            {
                ["endurance"] = new() { ["work"] = new JsonArray(new JsonObject { ["control"] = "stop" }) },
            },
        };
        Assert.Contains("the control stop", Assert.Throws<InvalidOperationException>(() => ScenarioFiles.All(suite)).Message);
    }

    [Fact]
    public void Every_durable_write_shape_models_its_outcome_and_the_rows_it_leaves()
    {
        var plain = WorkloadModel.Root(new("root")).Result;
        Assert.Equal(("Succeeded", "72", "", new TreeTotals(0, 0, 0, 3, 0, 0, 0, 0, 0)), Model(new("root", Variables: 3)));
        Assert.Equal(("Succeeded", plain, "", new TreeTotals(0, 0, 0, 0, 0, 3, 0, 0, 0)), Model(new("root", Notes: 3)));
        Assert.Equal(("Succeeded", plain, "", new TreeTotals(0, 0, 0, 0, 1, 0, 0, 0, 0)), Model(new("root", Progress: 3)));
        Assert.Equal(("Succeeded", "7", "", new TreeTotals(1, 1, 1, 0, 0, 0, 0, 0, 0)), Model(new("root", CallChildren: 1)));
        Assert.Equal(("Succeeded", "35", "", new TreeTotals(5, 5, 5, 0, 0, 0, 0, 0, 0)), Model(new("root", MapChildren: 5)));
        Assert.Equal(("Succeeded", "13", "", default(TreeTotals)), Model(new("root", Lock: true)));
        Assert.Equal(
            ("Succeeded", "1", "alert-raise=void alert-resolve=1", new TreeTotals(0, 0, 2, 0, 0, 0, 1, 0, 0)),
            Model(new("root", Alert: true))
        );
        Assert.Equal(("Succeeded", "expired", "", default(TreeTotals)), Model(new("root", Signal: "s", SignalTimeoutSeconds: 1)));
        Assert.Equal(("Succeeded", plain, "", default(TreeTotals)), Model(new("root", RescheduleSeconds: 1)));
        Assert.Equal(("Succeeded", plain, "", default(TreeTotals)), Model(new("root", Control: "pause")));
        Assert.Equal(("Failed", null, "", default(TreeTotals)), Model(new("root", Control: "fail")));
        Assert.Equal(("Cancelled", null, "", default(TreeTotals)), Model(new("root", Control: "cancel")));
        // A reset clears the steps and variables written before it; the result still counts them.
        Assert.Equal(("Succeeded", "60", "", default(TreeTotals)), Model(new("root", Steps: 2, Variables: 2, Control: "reset")));
        Assert.Equal(
            ["root", "root/call-0", "root/map/0", "root/map/1"],
            WorkloadModel.Expected([new("root", CallChildren: 1, MapChildren: 2)]).Select(e => e.Key)
        );

        static (string Status, string? Result, string Steps, TreeTotals Totals) Model(WorkInput input) =>
            (
                WorkloadModel.Root(input).Status,
                WorkloadModel.Root(input).Result,
                string.Join(' ', WorkloadModel.Root(input).Steps!),
                WorkloadModel.Totals(input)
            );
    }

    [Fact]
    public void Namespace_replacement_cannot_hide_behind_matching_keys_and_totals()
    {
        var checks = OutcomeCheck.Reconcile(
            [new("root", "Succeeded", "result", JobNamespace: "verify")],
            [new("root", "Succeeded", "result", JobNamespace: "verify-2")]
        );
        Assert.Contains(checks, c => c.Code == "namespace-identity" && !c.Passed);
    }

    [Fact]
    public void Cancellation_allows_declared_outcomes_but_still_checks_successful_results_and_exact_children()
    {
        ExpectedOutcome[] expected = [new("root/child-0", "CancelledOrSucceeded", "expected", "root")];
        Assert.All(OutcomeCheck.Reconcile(expected, [new("root/child-0", "Cancelled", null, "root")]), c => Assert.True(c.Passed));
        Assert.Contains(OutcomeCheck.Reconcile(expected, [new("root/child-0", "Succeeded", "wrong", "root")]), c => !c.Passed);
        Assert.Contains(OutcomeCheck.Reconcile(expected, [new("root/child-1", "Cancelled", null, "root")]), c =>
            c.Code == "missing-identity" && !c.Passed
        );
    }

    [Fact]
    public void A_liveness_deadline_grows_with_the_jobs_the_lease_a_kill_leaves_and_a_slow_measured_drain_up_to_its_ceiling()
    {
        var plan = Protocol.Plan("check", ["pg"], 1729);
        var floor = plan.Policy("liveness", "drain_seconds");
        Assert.Equal((int)(floor + 1001 / 2.0), plan.Deadline(1001, 0, null));
        Assert.Equal((int)(floor + 2 * 180 + 1001 / 2.0), plan.Deadline(1001, 180, null));
        Assert.Equal((int)(floor + 1001 / 2.0), plan.Deadline(1001, 0, 5000));
        Assert.Equal((int)(floor + 1001), plan.Deadline(1001, 0, 20));
        Assert.Equal(14400, plan.Deadline(10_000_000, 0, null));
    }

    [Fact]
    public void A_slow_serialized_drain_that_keeps_completing_is_not_a_liveness_failure()
    {
        var plan = Protocol.Plan("check", ["pg"], 1729);
        // 250 jobs queued on one concurrency key complete about once a second.
        var deadline = plan.Deadline(250, 0, null);
        Assert.True(deadline < 250);
        Assert.All(Enumerable.Range(0, 250), second => Assert.False(plan.DrainOverdue(second, 1, deadline)));
    }

    [Fact]
    public void A_drain_with_no_completion_for_the_stall_window_is_a_liveness_failure_past_its_deadline()
    {
        var plan = Protocol.Plan("check", ["pg"], 1729);
        var deadline = plan.Deadline(250, 0, null);
        var stall = plan.Policy("liveness", "stall_seconds");
        // The cohort's last completion lands at 200 s.
        Assert.False(plan.DrainOverdue(200 + stall - 1, stall - 1, deadline));
        Assert.True(plan.DrainOverdue(200 + stall, stall, deadline));
        // A stall fails only past the deadline, and completions never extend a drain past the ceiling.
        Assert.False(plan.DrainOverdue(deadline - 1, deadline - 1, deadline));
        Assert.True(plan.DrainOverdue(plan.Policy("liveness", "deadline_ceiling_seconds"), 0, deadline));
    }

    [Fact]
    public async Task A_case_wait_with_steady_completions_past_its_deadline_is_not_overdue()
    {
        var plan = WithStallSeconds(1);
        var remaining = 80L;
        // One completion lands per 25 ms poll, so the wait outlasts its zero deadline and the whole stall window.
        await plan.DrainAsync(() => Task.FromResult(--remaining), 0, TestContext.Current.CancellationToken);
        Assert.Equal(0, remaining);
    }

    [Fact]
    public async Task A_case_wait_with_no_completion_for_the_stall_window_is_overdue_past_its_deadline()
    {
        var plan = WithStallSeconds(1);
        var remaining = 5L;
        // The count falls from 5 to 3, then holds.
        await Assert.ThrowsAsync<TimeoutException>(() =>
            plan.DrainAsync(() => Task.FromResult(remaining = Math.Max(3, remaining - 1)), 0, TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public void An_interrupted_charge_may_fail_but_never_with_a_result_or_another_terminal_state()
    {
        ExpectedOutcome[] expected = [new("charge-0", "FailedOrSucceeded", "hash", Steps: ["effect=void"])];
        Assert.All(OutcomeCheck.Reconcile(expected, [new("charge-0", "Failed", null, Steps: ["effect=uncommitted"])]), c =>
            Assert.True(c.Passed)
        );
        Assert.All(OutcomeCheck.Reconcile(expected, [new("charge-0", "Succeeded", "hash", Steps: ["effect=void"])]), c =>
            Assert.True(c.Passed)
        );
        Assert.Contains(OutcomeCheck.Reconcile(expected, [new("charge-0", "Failed", "hash", Steps: ["effect=uncommitted"])]), c =>
            !c.Passed
        );
        Assert.Contains(OutcomeCheck.Reconcile(expected, [new("charge-0", "Cancelled", null)]), c => !c.Passed);
    }

    private static RunPlan WithStallSeconds(double seconds)
    {
        var plan = Protocol.Plan("check", ["pg"], 1729);
        var constants = JsonNode.Parse(plan.Constants.GetRawText())!;
        constants["liveness"]!["stall_seconds"] = seconds;
        return plan with { Constants = JsonElement.Parse(constants.ToJsonString()) };
    }

    /// <summary>Every pass of the plan's throughput ladder holding its first <paramref name="held"/> rates, then missing the next.</summary>
    private static CaseResult[] Climb(RunPlan plan, int held) =>
        [
            .. Enumerable
                .Range(1, ScenarioRunner.Passes(plan, plan.Scenario("throughput")))
                .SelectMany(pass =>
                    Rates
                        .Take(held)
                        .Select(rate => Trial(plan, "measure", pass, rate))
                        .Concat(held < Rates.Length ? [Trial(plan, "measure", pass, Rates[held], "UNSTABLE")] : [])
                ),
        ];

    private static double Offered(CaseResult trial) => trial.Metrics["offered_rate"].Value!.Value;

    /// <summary>A measured trial of the plan's throughput scenario on PostgreSQL, run with the topology its file writes.</summary>
    private static CaseResult Trial(RunPlan plan, string phase, int pass, double rate, string measurement = "VALID")
    {
        var scenario = plan.Scenario("throughput");
        Dictionary<string, Metric> metrics = new()
        {
            ["offered_rate"] = new(rate, "roots/second"),
            ["primary_rate"] = new(rate, "roots/second"),
            ["worker_processes"] = new(scenario.Workers["pg"], "processes"),
            ["namespace_count"] = new(scenario.Namespaces["pg"], "namespaces"),
            ["batch_size"] = new(scenario.JobsPerCall, "roots/call"),
        };
        if (scenario.Executors is { } executors)
        {
            metrics["executors_per_worker"] = new(executors, "executors");
        }
        return new("throughput", "pg", phase, pass, "PASS", null, "PASS", "PASS", "COMPLETE", measurement, metrics, ["checks.json"]);
    }

    private static CaseResult Passed(string id, string phase, int repetition) =>
        new(id, "pg", phase, repetition, "PASS", null, "PASS", "PASS", "COMPLETE", "NOT_MEASURED", [], ["checks.json"]);
}
