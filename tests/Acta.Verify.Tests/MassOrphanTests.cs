using Acta.Verify;
using Xunit;

namespace Acta.Verify.Tests;

/// <summary>The mass-orphan case's scenario, what it may be sized to, and the recovery bound it derives.</summary>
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
            Assert.False(MassOrphanCase.Fits(scenario.Jobs[provider], scenario.Workers[provider], cpus: 4), provider);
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
}
