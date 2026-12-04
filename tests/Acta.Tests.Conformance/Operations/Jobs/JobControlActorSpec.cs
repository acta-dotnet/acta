using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Conformance for who a job verb records: the operator it was given is its event's <c>actor</c> column, kept exactly
/// as supplied, and the details keep only the machine-readable facts.
/// </summary>
[ConformanceSpec(
    "control.actor",
    "A job verb records its operator as the event's actor",
    Area = "Control",
    Contract = "The operator a job verb acts as is its event's actor, byte-identical on every provider, and the event's details name no actor."
)]
[Deploys("add-numbers")]
public sealed class JobControlActorSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<JobControlActorSpec>>
{
    // Two-byte UTF-8 letters: a varchar column or an ASCII parameter would fold them.
    private const string Operator = "Jože Kovač";

    [Theory(DisplayName = "The operator who applied a job verb is the event's actor, and the details name no actor")]
    [InlineData("pause", EventCode.JobPaused)]
    [InlineData("resume", EventCode.JobResumed)]
    [InlineData("cancel", EventCode.JobCancelled)]
    [InlineData("restart", EventCode.JobRestarted)]
    [InlineData("reschedule", EventCode.JobRescheduled)]
    [InlineData("reprioritize", EventCode.JobReprioritized)]
    [InlineData("update-input", EventCode.JobInputUpdated)]
    public async Task Operator_is_the_events_actor(string verb, EventCode recorded)
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);
        if (verb == "resume")
        {
            await JobStateStaging.SetStatusAsync(Db, job.JobId, JobStatusCode.Paused, ct);
        }
        else if (verb == "restart")
        {
            await JobStateStaging.SetStatusAsync(Db, job.JobId, JobStatusCode.Succeeded, ct);
        }

        var acting = Jobs.As(Operator);
        var action = verb switch
        {
            "pause" => (await acting.PauseAsync(job, "why", ct: ct)).Action,
            "resume" => (await acting.ResumeAsync(job, "why", ct: ct)).Action,
            "cancel" => (await acting.CancelAsync(job, "why", ct: ct)).Action,
            "restart" => (await acting.RestartAsync(job, "why", ct: ct)).Action,
            "reschedule" => (await acting.RescheduleAsync(job, DateTime.UtcNow.AddHours(1), "why", ct: ct)).Action,
            "reprioritize" => (await acting.ReprioritizeAsync(job, JobPriorityCode.High, "why", ct: ct)).Action,
            "update-input" => (await acting.UpdateInputAsync(job, JobPayload.Json(new AddNumbers(4, 5)), "why", ct: ct)).Action,
            _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, null),
        };

        Assert.Equal(ControlAction.Applied, action);
        var evt = await ReadSingleEventAsync(job.JobId, recorded, ct);
        Assert.Equal(Operator, evt.Actor);
        Assert.Null(EventDetail(evt, "actor"));
    }

    [Fact(DisplayName = "Each As answer records its own operator, through a handle too, and the operations it came from record none")]
    public async Task Each_As_answer_keeps_its_own_operator()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3)));
        var first = Jobs.As(Operator);
        var second = Jobs.As("second-operator");
        var held = await first.EnqueueAsync(request, ct);
        var other = await Jobs.EnqueueAsync(request, ct);
        var plain = await Jobs.EnqueueAsync(request, ct);

        await held.CancelAsync("why", ct);
        await second.CancelAsync(other, "why", ct: ct);
        await Jobs.CancelAsync(plain, "why", ct: ct);

        Assert.Equal(Operator, (await ReadSingleEventAsync(held.JobId, EventCode.JobCancelled, ct)).Actor);
        Assert.Equal("second-operator", (await ReadSingleEventAsync(other.JobId, EventCode.JobCancelled, ct)).Actor);
        Assert.Null((await ReadSingleEventAsync(plain.JobId, EventCode.JobCancelled, ct)).Actor);
    }
}
