using System.Diagnostics;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Worker;

[ConformanceSpec(
    "chaos.signal-step-wake",
    "Signals, a failed step, and lost wakes converge without timing assumptions",
    Area = "Chaos",
    Contract = "Signals raised before or after waiter creation, a failed step, and lost wake notifications each produce one legal final state."
)]
[Deploys("chaos-counting", "job-step-fail", "job-wait-signal")]
public sealed class SignalStepWakeChaosSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<SignalStepWakeChaosSpec>>
{
    private ControlledWakeup _wakeup = null!;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        base.ConfigureServices(services, testNamespace);
        _wakeup = services.AddControlledWakeup();
        services.Configure<JobsOptions>(o =>
        {
            o.Advanced.RunSystemJobs = false;
            o.Advanced.SafetyPollInterval = TimeSpan.FromMinutes(5);
        });
    }

    [Fact(DisplayName = "Signal raised before a waiter exists is read without suspending")]
    public async Task Signal_before_waiter_exists_is_read_without_suspend()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await ChaosSpecHelpers.EnqueueNoPayloadAsync(Jobs, TestNamespace, "job-wait-signal", ct);

        // --- 1. Raise the signal before any waiter exists; the job stays Ready.
        var raise = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.Applied, raise.Action);
        Assert.Equal(JobStatusCode.Ready, raise.Status);

        // --- 2. One tick reads the pre-set signal and completes without suspending.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatusCode.Succeeded, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);

        var events = await GetEventsByJobId.Run(Services, enqueued.JobId, ct);
        Assert.Single(events, e => e.EventCode == EventCode.JobSignalRaised);
        Assert.DoesNotContain(events, e => e.EventCode == EventCode.JobSuspended);
        Assert.DoesNotContain(events, e => e.EventCode == EventCode.JobResumed);
    }

    [Fact(DisplayName = "Signal raised after a waiter exists resumes the suspended job")]
    public async Task Signal_after_waiter_exists_resumes_suspended_job()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await ChaosSpecHelpers.EnqueueNoPayloadAsync(Jobs, TestNamespace, "job-wait-signal", ct);

        // --- 1. First tick creates the waiter and suspends the job.
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(enqueued, ct));
        Assert.Equal(JobStatusCode.Suspended, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);

        // --- 2. Raising the signal resumes the job; the next tick completes it.
        var raise = await Jobs.RaiseSignalAsync(enqueued, "go", JobPayload.None, ct: ct);
        Assert.Equal(ControlAction.Applied, raise.Action);
        Assert.Equal(JobStatusCode.Ready, raise.Status);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(enqueued, ct));

        var events = (await GetEventsByJobId.Run(Services, enqueued.JobId, ct)).ToList();
        var suspended = Assert.Single(events, e => e.EventCode == EventCode.JobSuspended);
        // RaiseJobSignal records the raise without moving status; the Suspended->Ready transition is the
        // separate JobResumed event it writes for the same attempt. Written in one transaction, the two carry no order,
        // and the timeline holds both after the suspend.
        var raised = Assert.Single(events, e => e.EventCode == EventCode.JobSignalRaised);
        var resumed = Assert.Single(events, e => e.EventCode == EventCode.JobResumed);
        Assert.Equal(raised.ExecutionNumber, resumed.ExecutionNumber);
        Assert.True(events.IndexOf(suspended) < Math.Min(events.IndexOf(raised), events.IndexOf(resumed)));
        // The raise names its signal; that it released the job is the resume's reason.
        Assert.Equal((null, EventReason.SignalReleased), (raised.Reason, resumed.Reason));
    }

    [Fact(DisplayName = "A failed at-most-once step fails the parent exactly once")]
    public async Task Failed_step_fails_parent_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await ChaosSpecHelpers.EnqueueNoPayloadAsync(Jobs, TestNamespace, "job-step-fail", ct);

        // --- 1. The at-most-once body throws, which fails the step for good and fails the parent.
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        // --- 2. The step is Failed (no read operation, read the row).
        var step = Assert.Single(await Db.From<StepEntity>().Where(a => a.JobId == enqueued.JobId).ToListAsync(ct));
        Assert.Equal(StepStatusCode.Failed, step.Status);

        // --- 3. The parent is Failed at once: an uncaught step failure is non-retryable.
        var job = await Jobs.GetAsync(enqueued, ct);
        Assert.NotNull(job);
        Assert.Equal(JobStatusCode.Failed, job!.Status);

        var events = await GetEventsByJobId.Run(Services, enqueued.JobId, ct);
        var failed = Assert.Single(events, e => e.EventCode == EventCode.JobFailed);
        Assert.Equal(EventReason.NonRetryableException, failed.Reason);
        Assert.DoesNotContain(events, e => e.EventCode == EventCode.JobRescheduled);
        Assert.Equal(1, JobStepProbes.BodyInvocations[enqueued.JobId]);
    }

    [Fact(DisplayName = "Lost wake notification is recovered by the safety poll path")]
    public async Task Wake_notification_lost_is_recovered_by_poll_path()
    {
        var ct = TestContext.Current.CancellationToken;
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loop = Runtime.RunLoopAsync(loopCts.Token);
        await _wakeup.WaiterReady.WaitAsync(ct);

        // --- 1. Enqueue wakes the loop, then we drop the wake to force the poll path.
        var enqueued = await ChaosSpecHelpers.EnqueueNoPayloadAsync(Jobs, TestNamespace, "chaos-counting", ct);
        Assert.True(_wakeup.WakeCount > 0);
        Assert.Equal(JobStatusCode.Ready, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);

        // --- 2. The safety poll claims and completes the job without a delivered wake. The
        // discriminator is the JobCompletion wake, published only after the terminal completion
        // write returns: awaiting it proves the poll path ran the job to completion. Each release
        // stands for one safety-poll expiry, so a poll whose claim skipped the row is followed by
        // the next, as in production.
        var completed = _wakeup.WaitForWakeAsync(WorkerWakeupChannelKind.JobCompletion, threshold: 1, ct);
        var waited = Stopwatch.StartNew();
        while (!completed.IsCompleted)
        {
            Assert.True(waited.Elapsed < SpecWaits.Gate, $"the safety poll did not complete the job in {SpecWaits.Gate.TotalSeconds} s");
            _wakeup.ReleaseWait(WorkerWakeupWaitStatus.TimedOut);
            await Task.WhenAny(completed, Task.Delay(250, ct));
        }
        await completed;

        await loopCts.CancelAsync();
        await loop;
        Assert.Equal(JobStatusCode.Succeeded, (await Jobs.GetStatusAsync(enqueued, ct))?.Status);
    }
}
