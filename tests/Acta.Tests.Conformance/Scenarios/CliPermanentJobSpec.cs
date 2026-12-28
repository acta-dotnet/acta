using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for the jobs CLI on a permanent job, which has no key and whose ref no enqueue answered: its namespace and
/// name address it.
/// </summary>
[ConformanceSpec(
    "cli.permanent-job",
    "The CLI reaches a permanent job by its namespace and name",
    Area = "Control",
    Contract = "A namespace and job name that no job has as its key address that definition's permanent job, and a verb that runs it now gives it one manual firing."
)]
[Deploys("add-numbers", "recurring-ping")]
public sealed class CliPermanentJobSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CliPermanentJobSpec>>
{
    [Fact(DisplayName = "A namespace and job name address the permanent job, and a job whose key is that text wins over it")]
    public async Task A_path_addresses_the_permanent_job_unless_a_job_has_it_as_its_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestNamespace}/recurring-ping";
        var permanent = (await PermanentJobAsync(ct)).JobRef;
        var runner = CreateRunner(out var output);

        Assert.Equal(0, await runner.RunAsync(Parse($"pause {path}"), ct));
        Assert.Equal(JobStatus.Paused, (await Jobs.GetStatusAsync(permanent, ct))?.Status);
        Assert.StartsWith($"'{path}' is read as <ns>/<job>: the permanent job {permanent}.", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await runner.RunAsync(Parse($"resume {path}"), ct));

        var keyed = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", IdempotencyKey: path), ct);
        var keyedRunner = CreateRunner(out var keyedOutput);

        Assert.Equal(0, await keyedRunner.RunAsync(Parse($"pause {path}"), ct));
        Assert.Equal(JobStatus.Paused, (await Jobs.GetStatusAsync(keyed, ct))?.Status);
        Assert.Equal(JobStatus.Idle, (await Jobs.GetStatusAsync(permanent, ct))?.Status);
        Assert.StartsWith($"job: {keyed.JobRef}", keyedOutput.ToString(), StringComparison.Ordinal);

        // A definition with no schedule has no permanent job, whatever its jobs.
        Assert.Equal(2, await keyedRunner.RunAsync(Parse($"info {TestNamespace}/add-numbers"), ct));
    }

    [Fact(DisplayName = "Schedule trigger fires the permanent job once, names it, and is rejected while that firing is outstanding")]
    public async Task Schedule_trigger_fires_the_permanent_job_and_names_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var trigger = $"schedule trigger {TestNamespace}/recurring-ping/every-5-minutes --reason rerun --actor ops-alice";
        var permanent = await PermanentJobAsync(ct);
        var runner = CreateRunner(out var output);

        Assert.Equal(0, await runner.RunAsync(Parse(trigger), ct));
        Assert.Contains($"job: {permanent.JobRef}", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(permanent.JobRef, ct))?.Status);
        var audit = await ReadSingleEventAsync(permanent.JobId, EventCode.ScheduleTriggered, ct);
        Assert.Equal(("ops-alice", "rerun"), (audit.Actor, audit.EventMessage));

        var again = CreateRunner(out var refused);
        Assert.Equal(1, await again.RunAsync(Parse(trigger), ct));
        Assert.Contains("action: rejected", refused.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("job:", refused.ToString(), StringComparison.Ordinal);
    }

    private CliCommandRunner CreateRunner(out StringWriter output)
    {
        output = new StringWriter();
        return new CliCommandRunner(
            Jobs,
            [Runtime],
            [TestNamespace],
            output,
            output,
            clock: Services.GetRequiredService<IClockOperations>(),
            operations: Services.GetRequiredService<JobsOperations>()
        );
    }

    private static CliCommand Parse(string commandLine)
    {
        Assert.True(CliCommandParser.TryParse(commandLine.Split(' '), out var command, out var error), error);
        return command;
    }

    private async Task<GetJobResponse> PermanentJobAsync(CancellationToken ct)
    {
        var schedule = await Jobs.Schedules.GetAsync(new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes"), ct);
        return (await Jobs.GetAsync(schedule!.JobRef!.Value, ct))!;
    }
}
