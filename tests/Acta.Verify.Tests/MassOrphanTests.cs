using Acta.Verify;
using Xunit;

namespace Acta.Verify.Tests;

/// <summary>
/// The mass-orphan case's scenario, what it may be sized to, the recovery bound it derives, the bound it holds each
/// reclaim call to, and the counts it reports.
/// </summary>
public sealed class MassOrphanTests
{
    [Fact]
    public void Every_database_runs_a_crowd_the_workers_can_hold_at_once()
    {
        var plan = Protocol.Plan("release", Protocol.AllProviders, 1729, ["mass-orphan"]);
        var scenario = plan.Scenario("mass-orphan");
        foreach (var provider in Protocol.AllProviders)
        {
            Assert.Null(ScenarioRunner.Unwritten(scenario, provider));
            Assert.Null(scenario.Executors);
            Assert.Equal(1024, scenario.Jobs[provider]);
            Assert.Equal(16, scenario.Workers[provider]);
            Assert.True(MassOrphanCase.Fits(scenario.Jobs[provider], scenario.Workers[provider], cpus: 16), provider);
            Assert.False(MassOrphanCase.Fits(scenario.Jobs[provider], scenario.Workers[provider], cpus: 15), provider);
        }
    }

    [Fact]
    public void A_crowd_a_batch_could_take_or_the_workers_cannot_hold_is_refused()
    {
        var scenario = Protocol.Plan("release", ["pg"], 1729, ["mass-orphan"]).Scenario("mass-orphan");
        ScenarioRunner.Validate(scenario);
        Assert.Throws<InvalidOperationException>(() =>
            ScenarioRunner.Validate(scenario with { Jobs = new Dictionary<string, int> { ["pg"] = 1000 } })
        );
        Assert.Throws<InvalidOperationException>(() =>
            ScenarioRunner.Validate(scenario with { Workers = new Dictionary<string, int> { ["pg"] = 15 } })
        );
        Assert.Throws<InvalidOperationException>(() => ScenarioRunner.Validate(scenario with { Executors = 40 }));
    }

    [Fact]
    public void Recovery_is_bounded_by_one_window_and_a_command_timeout_a_batch()
    {
        // 1,500 jobs take 15 batches of 100; the product's command timeout is 30 seconds, and a window of a 2 s heartbeat and an 8 s lease is 10.
        Assert.Equal(15, MassOrphanCase.Batches(1500));
        Assert.Equal(12, MassOrphanCase.Batches(1101));
        Assert.Equal(10 + 15 * 30, MassOrphanCase.RecoveryBound(TimeSpan.FromSeconds(10), 1500));
    }

    /// <summary>A pass over <paramref name="sizes"/>: each call reads on from the row the one before answered, and the last answers none.</summary>
    private static ReclaimCall[] Pass(params int[] sizes)
    {
        List<ReclaimCall> calls = [];
        var after = 0L;
        foreach (var size in sizes)
        {
            var last = calls.Count == sizes.Length - 1;
            calls.Add(
                new(AfterWorkerId: 7, AfterJobId: after, Reclaimed: size, RepairedLanes: 0, last ? null : 7, last ? null : after + size)
            );
            after += size;
        }
        return [.. calls];
    }

    private static string[] Failed(Check[] checks) => [.. checks.Where(c => !c.Passed).Select(c => c.Code)];

    [Fact]
    public void A_pass_of_calls_of_a_batch_or_less_that_add_up_to_the_ledger_passes()
    {
        // The check takes no instant, so a clock that stands still across these eleven calls cannot move it.
        var calls = Pass(100, 100, 100, 100, 100, 100, 100, 100, 100, 100, 24);

        Assert.Empty(Failed(ReclaimCalls.Check(calls, ended: 1024)));
    }

    [Fact]
    public void A_call_that_settled_more_than_a_batch_fails()
    {
        Assert.Equal(["reclaim-call-size"], Failed(ReclaimCalls.Check(Pass(100, 101, 100), ended: 301)));
        Assert.Equal(["reclaim-call-size"], Failed(ReclaimCalls.Check(Pass(600), ended: 600)));
    }

    [Fact]
    public void A_call_that_answers_a_row_no_further_on_fails()
    {
        ReclaimCall[] calls = [new(7, 500, 100, 0, 7, 500), new(7, 500, 100, 0, 6, 900), new(7, 500, 24, 0, null, null)];

        Assert.Equal(["reclaim-progress"], Failed(ReclaimCalls.Check(calls, ended: 224)));
        // A later worker's first job is further on, whatever its id.
        Assert.Empty(Failed(ReclaimCalls.Check([new(7, 500, 100, 0, 8, 3), new(8, 3, 0, 0, null, null)], ended: 100)));
    }

    [Fact]
    public void Calls_that_settled_fewer_or_more_attempts_than_the_ledger_records_fail()
    {
        Assert.Equal(["reclaim-accounting"], Failed(ReclaimCalls.Check(Pass(100, 100), ended: 1024)));
        Assert.Equal(["reclaim-accounting"], Failed(ReclaimCalls.Check(Pass(100, 100), ended: 100)));
        Assert.Equal(["reclaim-accounting"], Failed(ReclaimCalls.Check([], ended: 1024)));
    }

    [Fact]
    public void A_worker_reports_a_call_on_one_line_the_harness_reads_back()
    {
        var call = new ReclaimCall(AfterWorkerId: 7, AfterJobId: 500, Reclaimed: 100, RepairedLanes: 2, NextWorkerId: 8, NextJobId: 3);

        Assert.DoesNotContain('\n', call.Line());
        Assert.Equal(call, ReclaimCall.Parse(call.Line()));
        Assert.Equal(
            call with
            {
                NextWorkerId = null,
                NextJobId = null,
            },
            ReclaimCall.Parse((call with { NextWorkerId = null, NextJobId = null }).Line())
        );
        Assert.Null(ReclaimCall.Parse("ACTA_VERIFY_READY"));
    }

    [Fact]
    public void The_written_result_holds_what_was_expected_what_ran_and_what_the_ledger_counted_apart()
    {
        // The case killed 1,024 running attempts, and the ledger holds 1,024 orphaned events.
        Dictionary<string, Metric> measured = new()
        {
            ["expected_orphaned_attempts"] = new(1024, "attempts"),
            ["running_at_kill"] = new(1024, "attempts"),
        };
        var counted = LedgerValidation.Counted(
            measured,
            new Dictionary<string, double> { ["orphaned_attempts"] = 1024, ["workers_marked_dead"] = 16 }
        );
        var result = CaseResult.Incomplete("mass-orphan", "sqlite", "fault", "Synthetic.") with { Metrics = counted };

        var written = System.Text.Json.Nodes.JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(result, VerifyJson.Default.CaseResult)
        )!["metrics"]!;
        Assert.Equal(1024, written["orphaned_attempts"]!["value"]!.GetValue<double>());
        Assert.Equal("count", written["orphaned_attempts"]!["unit"]!.GetValue<string>());
        Assert.Equal(1024, written["expected_orphaned_attempts"]!["value"]!.GetValue<double>());
        Assert.Equal(1024, written["running_at_kill"]!["value"]!.GetValue<double>());
        Assert.Equal(16, written["workers_marked_dead"]!["value"]!.GetValue<double>());
    }

    [Fact]
    public void A_case_metric_under_the_name_of_a_ledger_count_is_refused()
    {
        // Added together, the two read 2,048 for 1,024 attempts.
        Dictionary<string, Metric> measured = new() { ["orphaned_attempts"] = new(1024, "attempts") };

        var refused = Assert.Throws<InvalidOperationException>(() =>
            LedgerValidation.Counted(measured, new Dictionary<string, double> { ["orphaned_attempts"] = 1024 })
        );

        Assert.Contains("orphaned_attempts", refused.Message, StringComparison.Ordinal);
    }
}
