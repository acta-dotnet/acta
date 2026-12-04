using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Operator ReprioritizeAsync: changes a job's claim priority. Unlike the other lifecycle verbs, any
/// non-terminal row (including in-flight) accepts the change - only the NEXT claim is affected, so
/// status and cursor are left alone; only terminal jobs are rejected.
/// </summary>
[ConformanceSpec(
    "job.reprioritize",
    "Operator reprioritize changes claim priority, rejecting only terminal jobs.",
    Area = "Control",
    Contract = "ReprioritizeAsync sets job_priority_code on any non-terminal row (including in-flight), leaving status and cursor unchanged, and rejects terminal rows."
)]
[Deploys("add-numbers")]
public sealed class ReprioritizeJobSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ReprioritizeJobSpec>>
{
    [Fact(DisplayName = "ReprioritizeAsync changes a Ready job's priority and bumps the runtime version")]
    public async Task Reprioritize_ready_job_changes_priority()
    {
        var ct = TestContext.Current.CancellationToken;

        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        var before = await ReadJobAsync(enqueued.JobId, ct);

        var result = await Jobs.As("spec-actor").ReprioritizeAsync(enqueued, JobPriorityCode.Critical, "ops", ct: ct);

        Assert.Equal(ControlAction.Applied, result.Action);
        Assert.Equal(JobStatusCode.Ready, result.Status);

        var snapshot = await Jobs.GetAsync(enqueued, ct);
        Assert.NotNull(snapshot);
        Assert.Equal(JobStatusCode.Ready, snapshot!.Status);
        Assert.Equal(JobPriorityCode.Critical, snapshot.Priority);

        var after = await ReadJobAsync(enqueued.JobId, ct);
        Assert.True(after.Version > before.Version);

        var evt = await ReadSingleEventAsync(enqueued.JobId, EventCode.JobReprioritized, ct);
        Assert.Equal("spec-actor", evt.Actor);
        Assert.Null(EventDetail(evt, "actor"));
    }

    [Fact(DisplayName = "ReprioritizeAsync accepts an in-flight job without changing its status")]
    public async Task Reprioritize_executing_job_changes_priority_in_place()
    {
        var ct = TestContext.Current.CancellationToken;

        var executingJob = await EnqueueAsync(ct);
        await SetJobStatusAsync(Db, executingJob, (byte)JobStatusCode.Executing, ct);

        var result = await Jobs.ReprioritizeAsync(JobLookup.ById(executingJob), JobPriorityCode.High, ct: ct);

        Assert.Equal(ControlAction.Applied, result.Action);
        Assert.Equal(JobStatusCode.Executing, result.Status);

        var after = await ReadJobAsync(executingJob, ct);
        Assert.Equal(JobStatusCode.Executing, after.Status);
        Assert.Equal(JobPriorityCode.High, after.Priority);
    }

    [Fact(DisplayName = "ReprioritizeAsync rejects a terminal job without mutating it")]
    public async Task Reprioritize_rejects_terminal()
    {
        var ct = TestContext.Current.CancellationToken;

        var completedJob = (await EnqueueAndRunAsync("add-numbers", new AddNumbers(2, 3), ct)).JobId;
        var before = await ReadJobAsync(completedJob, ct);

        var result = await Jobs.ReprioritizeAsync(JobLookup.ById(completedJob), JobPriorityCode.Bulk, ct: ct);

        Assert.Equal(ControlAction.Rejected, result.Action);
        Assert.Equal(JobStatusCode.Succeeded, result.Status);

        var after = await ReadJobAsync(completedJob, ct);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Priority, after.Priority);
    }

    [Fact(DisplayName = "ReprioritizeAsync returns NotFound for an unknown lookup")]
    public async Task Reprioritize_unknown_is_notfound()
    {
        var ct = TestContext.Current.CancellationToken;
        var result = await Jobs.ReprioritizeAsync(JobLookup.ById(999_999_999_999L), JobPriorityCode.High, ct: ct);
        Assert.Equal(ControlAction.NotFound, result.Action);
    }

    [Theory(DisplayName = "ReprioritizeAsync refuses a priority that is not a band")]
    [InlineData(JobPriorityCode.Unspecified)]
    [InlineData((JobPriorityCode)60)]
    public async Task Reprioritize_refuses_a_priority_that_is_not_a_band(JobPriorityCode priority)
    {
        var ct = TestContext.Current.CancellationToken;
        var jobId = await EnqueueAsync(ct);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await Jobs.ReprioritizeAsync(JobLookup.ById(jobId), priority, ct: ct)
        );

        Assert.Equal(JobPriorityCode.Normal, (await ReadJobAsync(jobId, ct)).Priority);
    }

    private async Task<long> EnqueueAsync(CancellationToken ct)
    {
        var enqueued = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))),
            ct
        );
        return enqueued.JobId;
    }

    private static Task SetJobStatusAsync(IDbSession db, long jobId, byte statusCode, CancellationToken ct) =>
        JobStateStaging.SetStatusAsync(db, jobId, statusCode, ct);
}
