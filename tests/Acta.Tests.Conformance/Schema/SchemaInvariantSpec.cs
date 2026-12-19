using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Schema;

/// <summary>
/// Rules every writer keeps, held by the database too. Each violating statement is paired with a compliant one, so a
/// fact proves the constraint fired and not that the statement's shape was invalid.
/// </summary>
[ConformanceSpec(
    "schema.invariants",
    "The schema refuses a row that breaks a rule every writer keeps",
    Area = "Schema",
    Contract = "The baseline refuses a definition limit out of its range, half a default input, a parent without its lineage root, and two lane members at one position."
)]
[Deploys("add-numbers")]
public sealed class SchemaInvariantSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<SchemaInvariantSpec>>
{
    [Fact(
        DisplayName = "A concurrency limit is held to 1 through 1024, an execution timeout to its ceiling, and a default input to its format"
    )]
    public async Task Definitions_checks_hold_a_concurrency_limit_a_timeout_ceiling_and_the_default_input_pair()
    {
        var ct = TestContext.Current.CancellationToken;
        var seeder = new ActaTestSeeder(Db);
        var nsId = await seeder.SeedJobNamespaceAsync(Unique("defs-ck"), ct: ct);
        var defId = await seeder.SeedJobDefinitionAsync(nsId, Unique("defs-ck-def"), ct: ct);
        var definition = Db.From<DefinitionEntity>().Where(d => d.Id == defId);
        const int limit = JobDefinitionRegistration.MaxConcurrencyLimit;
        const int ceiling = JobDefinitionRegistration.MaxExecutionTimeoutSeconds;

        Assert.Equal(
            1,
            await definition.UpdateOnlyAsync(() => new DefinitionEntity { ConcurrencyLimit = 1, ConcurrencyLimitOverride = limit }, ct)
        );
        await Assert.ThrowsAnyAsync<DbException>(() => definition.UpdateOnlyAsync(() => new DefinitionEntity { ConcurrencyLimit = 0 }, ct));
        await Assert.ThrowsAnyAsync<DbException>(() =>
            definition.UpdateOnlyAsync(() => new DefinitionEntity { ConcurrencyLimit = limit + 1 }, ct)
        );
        await Assert.ThrowsAnyAsync<DbException>(() =>
            definition.UpdateOnlyAsync(() => new DefinitionEntity { ConcurrencyLimitOverride = 0 }, ct)
        );
        await Assert.ThrowsAnyAsync<DbException>(() =>
            definition.UpdateOnlyAsync(() => new DefinitionEntity { ConcurrencyLimitOverride = limit + 1 }, ct)
        );

        Assert.Equal(
            1,
            await definition.UpdateOnlyAsync(
                () => new DefinitionEntity { ExecutionTimeoutSeconds = ceiling, ExecutionTimeoutSecondsOverride = ceiling },
                ct
            )
        );
        await Assert.ThrowsAnyAsync<DbException>(() =>
            definition.UpdateOnlyAsync(() => new DefinitionEntity { ExecutionTimeoutSeconds = ceiling + 1 }, ct)
        );
        await Assert.ThrowsAnyAsync<DbException>(() =>
            definition.UpdateOnlyAsync(() => new DefinitionEntity { ExecutionTimeoutSecondsOverride = ceiling + 1 }, ct)
        );

        Assert.Equal(
            1,
            await definition.UpdateOnlyAsync(() => new DefinitionEntity { DefaultInputFormatId = 1, DefaultInput = new byte[] { 0 } }, ct)
        );
        await Assert.ThrowsAnyAsync<DbException>(() =>
            definition.UpdateOnlyAsync(() => new DefinitionEntity { DefaultInputFormatId = 0 }, ct)
        );
        await Assert.ThrowsAnyAsync<DbException>(() => definition.UpdateOnlyAsync(() => new DefinitionEntity { DefaultInput = null }, ct));
    }

    [Fact(DisplayName = "A job names its parent and its lineage root together or not at all")]
    public async Task Jobs_check_holds_a_parent_and_a_lineage_root_together()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 1)));
        var parent = (await Jobs.EnqueueAsync(request, ct)).JobId;
        var child = (await Jobs.EnqueueAsync(request, ct)).JobId;
        var job = Db.From<JobEntity>().Where(j => j.Id == child);

        await Assert.ThrowsAnyAsync<DbException>(() => job.UpdateOnlyAsync(() => new JobEntity { ParentJobId = parent }, ct));
        await Assert.ThrowsAnyAsync<DbException>(() => job.UpdateOnlyAsync(() => new JobEntity { LineageRootJobId = parent }, ct));
        Assert.Equal(1, await job.UpdateOnlyAsync(() => new JobEntity { ParentJobId = parent, LineageRootJobId = parent }, ct));
    }

    [Fact(DisplayName = "ux_jobs_state_lane_position refuses a second member of a lane at one position")]
    public async Task Jobs_state_index_holds_one_member_of_a_lane_to_a_position()
    {
        var ct = TestContext.Current.CancellationToken;
        var request = new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 1)), Lane: Unique("lane"));
        var first = (await Jobs.EnqueueAsync(request, ct)).JobId;
        var second = (await Jobs.EnqueueAsync(request, ct)).JobId;
        var taken = (await Db.From<JobStateEntity>().Where(r => r.Id == first).SingleOrDefaultAsync(ct))!.LanePosition;
        var member = Db.From<JobStateEntity>().Where(r => r.Id == second);

        await Assert.ThrowsAnyAsync<DbException>(() => member.UpdateOnlyAsync(() => new JobStateEntity { LanePosition = taken }, ct));
        Assert.Equal(1, await member.UpdateOnlyAsync(() => new JobStateEntity { LanePosition = taken + 100 }, ct));
    }
}
