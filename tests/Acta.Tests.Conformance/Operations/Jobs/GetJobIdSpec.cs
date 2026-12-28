using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Conformance for <c>GetJobId</c>: a ref, a root idempotency key or a permanent job's path resolves to the job's
/// internal id, an id lookup answers its own id, and a lookup that matches no job answers <c>null</c>.
/// </summary>
[ConformanceSpec(
    "get-job-id.resolve",
    "GetJobId resolves a ref, a key or a permanent job's path, null for no match",
    Area = "Reads",
    Contract = "GetJobId returns the id of the job a ref, a root idempotency key or a permanent job's path names, an id lookup's own id, and null when no job matches."
)]
[Deploys("add-numbers", "recurring-ping")]
public sealed class GetJobIdSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<GetJobIdSpec>>
{
    [Fact(DisplayName = "A ref and an idempotency key resolve to the enqueued job's id")]
    public async Task Ref_and_idempotency_key_resolve_to_the_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var idempotencyKey = Unique("get-job-id");
        var enqueued = await Jobs.EnqueueAsync(new AddNumbers(1, 2), o => o.IdempotencyKey(idempotencyKey), ct);
        var handler = Services.GetRequiredService<GetJobIdHandler>();

        var byRef = await handler.HandleAsync(new GetJobIdQuery(JobLookup.ByRef(enqueued.JobRef)), ct);
        var byKey = await handler.HandleAsync(new GetJobIdQuery(JobLookup.ByIdempotencyKey(TestNamespace, idempotencyKey)), ct);

        Assert.Equal(enqueued.JobId, byRef?.JobId);
        Assert.Equal(enqueued.JobId, byKey?.JobId);
    }

    [Fact(
        DisplayName = "A permanent job is found, paused, run now and explained by its definition's name, and an ordinary definition names no job"
    )]
    public async Task A_permanent_job_is_addressed_by_its_definition()
    {
        var ct = TestContext.Current.CancellationToken;
        var lookup = JobLookup.Permanent(TestNamespace, " Recurring-Ping ");
        var scheduled = await Jobs.Schedules.GetAsync(new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes"), ct);

        var found = await Jobs.GetAsync(lookup, ct);

        Assert.NotNull(found);
        Assert.Equal((JobKind.Permanent, scheduled!.JobRef), (found.Kind, found.JobRef));
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(lookup, ct: ct)).Action);
        Assert.Equal(JobStatus.Paused, (await Jobs.ExplainAsync(lookup, ct))?.Status);
        Assert.Equal(ControlAction.Applied, (await Jobs.RescheduleAsync(lookup, ct: ct)).Action);
        Assert.Equal(JobStatus.Ready, (await Jobs.GetStatusAsync(lookup, ct))?.Status);

        await Jobs.EnqueueAsync(new AddNumbers(1, 2), ct: ct);
        Assert.Null(await Jobs.GetAsync(JobLookup.Permanent(TestNamespace, "add-numbers"), ct));
        var missing = await Assert.ThrowsAnyAsync<Exception>(() =>
            Jobs.GetResultAsync<int>(JobLookup.Permanent(TestNamespace, "no-such-job"), ct)
        );
        Assert.Contains($"permanent job {TestNamespace}/no-such-job", missing.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "An id lookup answers its own id, and a ref or key that matches no job answers null")]
    public async Task Id_passes_through_and_a_miss_is_null()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = Services.GetRequiredService<GetJobIdHandler>();

        Assert.Equal(long.MaxValue, (await handler.HandleAsync(new GetJobIdQuery(JobLookup.ById(long.MaxValue)), ct))?.JobId);
        Assert.Null(await handler.HandleAsync(new GetJobIdQuery(JobLookup.ByRef(JobRef.New())), ct));
        // The all-zero ref is well formed and minted for no job.
        Assert.Null(await handler.HandleAsync(new GetJobIdQuery(JobLookup.ByRef(default)), ct));
        Assert.Null(await handler.HandleAsync(new GetJobIdQuery(JobLookup.ByIdempotencyKey(TestNamespace, "no-such-key")), ct));
    }
}
