using System.Collections.Immutable;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Definitions;

/// <summary>
/// One pass of a retire, which the retire runs until a pass finds no parked job: it cancels at most its size of the
/// retired definition's parked jobs, the lowest ids after its cursor, answers the highest id it read as the next pass's
/// cursor, cancels nothing once a registration has made the definition Active again, and waits for the namespace's
/// schedule lock, which a completion that releases capacity holds shared. The passes here cancel two jobs each.
/// </summary>
[ConformanceSpec(
    "definitions.retire-pass",
    "A retire pass cancels a bounded slice of the definition's parked jobs",
    Area = "Catalog",
    Contract = "A retire pass cancels at most its size of the retired definition's parked jobs, the lowest ids after its cursor, and none once the definition is Active again."
)]
[Deploys("job-wait-signal")]
public sealed class CancelDefinitionJobsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<CancelDefinitionJobsSpec>>
{
    [Fact(
        DisplayName = "A full pass cancels the two lowest parked ids after its cursor and answers the highest as the next cursor, and a short pass answers none"
    )]
    public async Task A_pass_cancels_its_slice_and_answers_the_next_cursor()
    {
        var ct = TestContext.Current.CancellationToken;
        var jobs = new List<EnqueueJobResponse>();
        for (var i = 0; i < 5; i++)
        {
            jobs.Add(await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct));
        }

        // A pass reads in id order, which is not write order on every server.
        jobs.Sort(static (a, b) => a.JobId.CompareTo(b.JobId));
        var definitionId = await RetireWithoutPassesAsync(ct);

        var first = (await PassAsync(definitionId, 0, ct)).NextAfterJobId;
        Assert.Equal(jobs[1].JobId, first);
        Assert.Equal(
            [JobStatusCode.Cancelled, JobStatusCode.Cancelled, JobStatusCode.Ready, JobStatusCode.Ready, JobStatusCode.Ready],
            await ReadStatusesAsync(jobs, ct)
        );

        var second = (await PassAsync(definitionId, first!.Value, ct)).NextAfterJobId;
        Assert.Equal(jobs[3].JobId, second);
        Assert.Null((await PassAsync(definitionId, second!.Value, ct)).NextAfterJobId);
        Assert.All(await ReadStatusesAsync(jobs, ct), status => Assert.Equal(JobStatusCode.Cancelled, status));
    }

    [Fact(DisplayName = "A pass after a registration made the definition Active again finds and cancels nothing")]
    public async Task A_pass_cancels_nothing_once_the_definition_is_active_again()
    {
        var ct = TestContext.Current.CancellationToken;
        var parked = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        var definitionId = await RetireWithoutPassesAsync(ct);

        var descriptors = ImmutableArray.Create(TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == "job-wait-signal"));
        await DefinitionTestOps.RegisterAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], descriptors, ct);

        Assert.Null((await PassAsync(definitionId, 0, ct)).NextAfterJobId);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(parked.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A pass with a mismatched namespace id finds and cancels nothing")]
    public async Task A_pass_with_a_mismatched_namespace_cancels_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var parked = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        var definitionId = await RetireWithoutPassesAsync(ct);

        var response = await Services
            .GetRequiredService<CancelDefinitionJobsHandler>()
            .HandleAsync(new CancelDefinitionJobsCommand(definitionId, -1, 0, 2, "retired", "spec-operator"), ct);

        Assert.Null(response.NextAfterJobId);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(parked.JobId, ct)).Status);
    }

    [Fact(
        DisplayName = "A pass waits for a holder of the namespace's shared schedule lock, as a completion that releases capacity is, then cancels"
    )]
    public async Task A_pass_waits_for_the_shared_schedule_lock()
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer at a time, so no second transaction can hold the lock.");
        var ct = TestContext.Current.CancellationToken;
        var parked = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        var definitionId = await RetireWithoutPassesAsync(ct);

        Task<CancelDefinitionJobsResponse> pending;
        var completion = await ScheduleLockGate.OpenAsync(Db, Runtime.RegisteredNamespaceIds[TestNamespace], exclusive: false, ct);
        try
        {
            pending = PassAsync(definitionId, 0, ct);
            await LockWaitProbe.WaitAsync(Db, PassSql, LockWait.ApplicationLock, pending, ct);
        }
        finally
        {
            await completion.DisposeAsync();
        }

        Assert.Null((await pending).NextAfterJobId);
        Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(parked.JobId, ct)).Status);
    }

    /// <summary>Text only the pass's statements carry, for <see cref="LockWaitProbe"/>.</summary>
    private string PassSql => Db.Provider == DbProvider.SqlServer ? "@p_pass_size" : "cancel_definition_jobs_lock";

    private async Task<int> RetireWithoutPassesAsync(CancellationToken ct)
    {
        Assert.Equal(
            ControlAction.Applied,
            await DefinitionTestOps.RetireWithoutPassesAsync(Services, TestNamespace, "job-wait-signal", "spec-operator", "retired", ct)
        );
        return (await Operations.Definitions.GetAsync(TestNamespace, "job-wait-signal", ct))!.DefinitionId;
    }

    private Task<CancelDefinitionJobsResponse> PassAsync(int definitionId, long afterJobId, CancellationToken ct) =>
        Services
            .GetRequiredService<CancelDefinitionJobsHandler>()
            .HandleAsync(
                new CancelDefinitionJobsCommand(
                    definitionId,
                    Runtime.RegisteredNamespaceIds[TestNamespace],
                    afterJobId,
                    2,
                    "retired",
                    "spec-operator"
                ),
                ct
            );
}
