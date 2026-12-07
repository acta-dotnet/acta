using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Catalog;

[ConformanceSpec(
    "chaos.maintenance-duplication",
    "Duplicated maintenance registration still has one slot and one claimant",
    Area = "Chaos",
    Contract = "A repeated deploy of the system maintenance jobs is idempotent, and the recurring maintenance slot is claimed by only one worker."
)]
[Deploys("add-numbers")]
public sealed class MaintenanceDuplicationChaosSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<MaintenanceDuplicationChaosSpec>>
{
    // A normal positive lease; the race here is decided by claim ownership.
    private const int LeaseTtlSeconds = 60;

    protected override bool RunSystemJobs => true;

    [Fact(DisplayName = "Maintenance registration is idempotent (no duplicate slot) and a due tick has exactly one claimant")]
    public async Task Maintenance_job_is_not_duplicated_and_claims_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];

        // --- 1. A second build deploys the same namespace and system jobs and starts its worker.
        await using var second = BuildSecondRuntimeProvider();
        var secondRuntime = second.GetServices<WorkerRuntime>().Single();
        await CatalogTestOps.DeployAndStartAsync(second, secondRuntime, ct);

        // --- 2. Registration is idempotent: one definition, one slot job, one schedule.
        var maintenanceDefinition = Assert.Single(
            await Db.From<DefinitionEntity>().Where(d => d.NamespaceId == ns && d.DefinitionName == "sys.retention").ToListAsync(ct)
        );
        var maintenanceJob = Assert.Single(
            await Db.From<JobEntity>().Where(j => j.NamespaceId == ns && j.DefinitionId == maintenanceDefinition.Id).ToListAsync(ct)
        );
        var schedule = Assert.Single(
            await Db.From<ScheduleEntity>()
                .Where(s => s.NamespaceId == ns && s.JobId == maintenanceJob.Id && s.ScheduleName == "default")
                .ToListAsync(ct)
        );
        Assert.Equal(maintenanceDefinition.Id, schedule.DefinitionId);

        // --- 3. Two workers race to claim the one due slot; exactly one wins.
        await ChaosSpecHelpers.SetReadyAsync(Db, maintenanceJob.Id, ct);
        var workers = await Db.From<WorkerEntity>().Where(w => w.NamespaceId == ns).ToListAsync(ct);
        Assert.Equal(2, workers.Count);

        var execution = Services.GetRequiredService<ExecutionOperations>();
        var claimed = await SpecWaits.RepeatUntilAsync(
            async () =>
            {
                var first = execution.ClaimJobAsync(
                    new ClaimOptions(ns, workers[0].Id, MaxBatch: 1),
                    LeaseTtlSeconds,
                    maintenanceJob.Id,
                    ct
                );
                var secondClaim = execution.ClaimJobAsync(
                    new ClaimOptions(ns, workers[1].Id, MaxBatch: 1),
                    LeaseTtlSeconds,
                    maintenanceJob.Id,
                    ct
                );
                await Task.WhenAll(first, secondClaim);
                return (await first).Jobs.Concat((await secondClaim).Jobs).ToList();
            },
            rows => rows.Count > 0,
            ct
        );
        Assert.Single(claimed);

        // Read the jobs_state row directly to assert which worker holds the execution lease.
        var row = await ReadJobAsync(maintenanceJob.Id, ct);
        Assert.Equal(JobStatusCode.Executing, row!.Status);
        Assert.Contains(row.LeasedByWorkerId, workers.Select(w => (int?)w.Id));
    }

    private ServiceProvider BuildSecondRuntimeProvider()
    {
        var services = new ServiceCollection();
        services.UseActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            j.OverrideNamespace<JobsOf<MaintenanceDuplicationChaosSpec>>(TestNamespace);
            j.OverrideNamespace<TestJobs.TestJobsManifest>(TestNamespace);
            j.AddWorker<JobsOf<MaintenanceDuplicationChaosSpec>>(w =>
            {
                w.OwnerTeam = "test";
                w.Description = GetType().FullName + ":second";
            });
        });
        services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = true);
        return services.BuildServiceProvider(validateScopes: true);
    }
}
