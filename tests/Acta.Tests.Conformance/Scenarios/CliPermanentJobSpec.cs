using System.Reflection;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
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
    Contract = "A namespace and job name address the definition's permanent job unless they name another job too, and a verb that runs it now gives it one manual firing."
)]
[Deploys("add-numbers", "recurring-ping")]
public sealed class CliPermanentJobSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CliPermanentJobSpec>>
{
    [Fact(DisplayName = "A namespace and job name address the permanent job, and are refused once a job has that text as its key")]
    public async Task A_path_addresses_the_permanent_job_unless_it_names_another_job_too()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestNamespace}/recurring-ping";
        var permanent = (await PermanentJobAsync(ct)).JobRef;
        var runner = CreateRunner(out var output);

        Assert.Equal(0, await runner.RunAsync(Parse($"pause {path}"), ct));
        Assert.Equal(JobStatus.Paused, (await Jobs.GetStatusAsync(permanent, ct))?.Status);
        Assert.StartsWith($"job: {permanent}", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, await runner.RunAsync(Parse($"resume {path}"), ct));

        var keyed = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", IdempotencyKey: path), ct);
        var keyedRunner = CreateRunner(out var keyedOutput);

        Assert.Equal(64, await keyedRunner.RunAsync(Parse($"pause {path}"), ct));
        Assert.StartsWith($"'{path}' names 2 jobs.", keyedOutput.ToString(), StringComparison.Ordinal);
        Assert.Contains($"  {keyed.JobRef}  ", keyedOutput.ToString(), StringComparison.Ordinal);
        Assert.Contains($"  {permanent}  ", keyedOutput.ToString(), StringComparison.Ordinal);
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(keyed, ct))?.Status);
        Assert.Equal(JobStatus.Idle, (await Jobs.GetStatusAsync(permanent, ct))?.Status);

        // With a namespace given, the text is a key there and nothing else.
        Assert.Equal(0, await keyedRunner.RunAsync(Parse($"pause {path} --ns {TestNamespace}"), ct));
        Assert.Equal(JobStatus.Paused, (await Jobs.GetStatusAsync(keyed, ct))?.Status);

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

    [Fact(DisplayName = "Schedule preview prints the firings of a declared schedule after an instant, paused or not")]
    public async Task Schedule_preview_prints_the_coming_firings()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = $"{TestNamespace}/recurring-ping/every-5-minutes";
        var preview = $"schedule preview {path} --from 2031-01-01T00:00:00Z --count 2";
        string[] expected =
        [
            $"schedule: {path}",
            "expression: */5 * * * * (UTC)",
            "2031-01-01 00:05:00 +00:00  2031-01-01T00:05:00Z",
            "2031-01-01 00:10:00 +00:00  2031-01-01T00:10:00Z",
        ];

        Assert.Equal(0, await CreateRunner(out var active).RunAsync(Parse(preview), ct));
        Assert.Equal(expected, active.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));

        await Jobs.Schedules.PauseAsync(new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes"), ct: ct);
        Assert.Equal(0, await CreateRunner(out var paused).RunAsync(Parse(preview), ct));
        Assert.Equal(active.ToString(), paused.ToString());
    }

    [Fact(DisplayName = "Debug gives an idle permanent job one manual firing, runs it here, and says the firing was manual")]
    public async Task Debug_fires_an_idle_permanent_job_and_runs_it()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var permanent = await PermanentJobAsync(ct);
        Assert.Equal(JobStatus.Idle, permanent.Status);
        var runner = CreateRunner(out var output);

        Assert.Equal(0, await runner.RunAsync(Parse($"debug {permanent.JobRef} --actor ops-alice"), ct));

        Assert.Contains("run: succeeded", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("firing: manual", output.ToString(), StringComparison.Ordinal);
        Assert.Empty(Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace)));
        Assert.Equal("ops-alice", (await ReadSingleEventAsync(permanent.JobId, EventCode.JobRescheduled, ct)).Actor);
        Assert.Equal(0, await CountEventsAsync(permanent.JobId, EventCode.JobRestarted, ct));
        Assert.Equal(JobStatus.Idle, (await Jobs.GetStatusAsync(permanent.JobRef, ct))?.Status);

        // A failed attempt is the exit code here too.
        RecurringPingHandler.FailWhileSequenceAtMost[TestNamespace] = 2;
        Assert.Equal(1, await CreateRunner(out _).RunAsync(Parse($"debug {permanent.JobRef}"), ct));
    }

    [Fact(
        DisplayName = "Debug on a permanent job another worker fires or runs first makes no second firing, and exits one unless the job was fired again"
    )]
    public async Task Debug_makes_no_second_firing_when_a_worker_wins()
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var schedule = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");
        var permanent = await PermanentJobAsync(ct);

        // A worker takes the firing debug made and finishes it before debug claims.
        var taken = CreateRunner(
            out var takenOutput,
            jobs: AroundReschedule.Wrap(Jobs, after: () => Runtime.RunOnceAsync(permanent.JobId, ct))
        );
        Assert.Equal(1, await taken.RunAsync(Parse($"debug {permanent.JobRef}"), ct));
        Assert.Contains("was not claimable", takenOutput.ToString(), StringComparison.Ordinal);
        Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace));
        Assert.Equal(JobStatus.Idle, (await Jobs.GetStatusAsync(permanent.JobRef, ct))?.Status);

        // The worker finishes it and a trigger fires the job again: debug runs that firing, which was due anyway, and does
        // not call it its own.
        async Task FinishAndFireAgainAsync()
        {
            await Runtime.RunOnceAsync(permanent.JobId, ct);
            await Jobs.Schedules.TriggerAsync(schedule, ct: ct);
        }
        var later = CreateRunner(out var laterOutput, jobs: AroundReschedule.Wrap(Jobs, after: FinishAndFireAgainAsync));
        Assert.Equal(0, await later.RunAsync(Parse($"debug {permanent.JobRef}"), ct));
        Assert.DoesNotContain("firing: manual", laterOutput.ToString(), StringComparison.Ordinal);
        Assert.Equal(3, RecurringPingHandler.TriggersFor(TestNamespace).Count);

        // The job is fired after debug read it Idle, so its version has moved and debug makes no firing of its own.
        var fired = CreateRunner(
            out var firedOutput,
            jobs: AroundReschedule.Wrap(Jobs, before: () => Jobs.Schedules.TriggerAsync(schedule, ct: ct))
        );
        Assert.Equal(1, await fired.RunAsync(Parse($"debug {permanent.JobRef}"), ct));
        Assert.Contains("version-conflict (status ready)", firedOutput.ToString(), StringComparison.Ordinal);
        Assert.Equal(3, RecurringPingHandler.TriggersFor(TestNamespace).Count);
        Assert.Equal(2, await CountEventsAsync(permanent.JobId, EventCode.JobRescheduled, ct));
    }

    /// <summary>The real <see cref="IJobs"/>, with another worker's or operator's act before or after each reschedule.</summary>
    public class AroundReschedule : DispatchProxy
    {
        private IJobs _inner = null!;
        private Func<Task>? _before;
        private Func<Task>? _after;

        public static IJobs Wrap(IJobs inner, Func<Task>? before = null, Func<Task>? after = null)
        {
            var proxy = Create<IJobs, AroundReschedule>();
            var self = (AroundReschedule)(object)proxy;
            (self._inner, self._before, self._after) = (inner, before, after);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name switch
            {
                nameof(IJobs.As) => Wrap((IJobs)targetMethod.Invoke(_inner, args)!, _before, _after),
                nameof(IJobs.RescheduleAsync) => RescheduleAsync(targetMethod, args),
                _ => targetMethod.Invoke(_inner, args),
            };

        private async Task<RescheduleJobResponse> RescheduleAsync(MethodInfo method, object?[]? args)
        {
            await (_before?.Invoke() ?? Task.CompletedTask);
            var response = await (Task<RescheduleJobResponse>)method.Invoke(_inner, args)!;
            await (_after?.Invoke() ?? Task.CompletedTask);
            return response;
        }
    }

    private CliCommandRunner CreateRunner(out StringWriter output, IJobs? jobs = null)
    {
        output = new StringWriter();
        return new CliCommandRunner(
            jobs ?? Jobs,
            [Runtime],
            [TestNamespace],
            output,
            output,
            clock: Services.GetRequiredService<IClockOperations>()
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
