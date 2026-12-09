using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Maintenance;

/// <summary>
/// Conformance for the tree rule of <c>PurgeExpiredJobs</c>: a job in a tree goes only once its direct parent and
/// every non-permanent ancestor above it have finished and are due themselves. Each fact seeds its trees as bare rows
/// in a namespace no worker serves, so nothing but the walk touches them, and walks with a cutoff a minute past the
/// database clock until a whole walk deletes nothing more.
/// </summary>
[ConformanceSpec(
    "purge-expired-jobs.root",
    "Purge keeps a tree until its ancestors have finished and are due",
    Area = "Retention",
    Contract = "A job in a tree is purged only once its parent and every non-permanent ancestor above it have finished and are due."
)]
public sealed class PurgeExpiredJobsRootSpec : ActaStorageTestBase<ConformanceFixture>
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    [Fact(DisplayName = "A root that has not finished, or is not yet due, keeps its finished and due descendants")]
    public async Task An_unfinished_or_undue_root_keeps_its_descendants()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var waiting = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Suspended, null, ct);
        var undue = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now + (24 * Hour), ct);
        var kept = new List<long> { waiting.Id, undue.Id };
        foreach (var root in new[] { waiting, undue })
        {
            var middle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, root);
            var leaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Failed, now - (3 * Hour), ct, middle);
            kept.AddRange([middle.Id, leaf.Id]);
        }
        // An expired job outside any tree goes on the same walks.
        await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);

        await DrainAsync(TestNamespaceId, ct);

        Assert.Equal(kept.Order(), await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "A finished, due root lets its tree drain, and an unfinished middle job still keeps its own child")]
    public async Task A_due_root_lets_its_tree_drain()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var root = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);
        var middle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, root);
        await SeedAsync(TestNamespaceId, definition, JobStatusCode.Cancelled, now - (3 * Hour), ct, middle);
        // The root's rule alone would let this child go, and its waiting parent would run it again on resuming.
        var dueRoot = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);
        var waitingMiddle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Suspended, null, ct, dueRoot);
        var child = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, waitingMiddle);

        await DrainAsync(TestNamespaceId, ct);

        Assert.Equal(new[] { dueRoot.Id, waitingMiddle.Id, child.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "A root or a parent due exactly at the cutoff keeps its descendants as it keeps itself")]
    public async Task A_root_or_parent_at_the_cutoff_keeps_its_descendants()
    {
        var ct = TestContext.Current.CancellationToken;
        var cutoff = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var root = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, cutoff, ct);
        var middle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, cutoff - (2 * Hour), ct, root);
        var leaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, cutoff - (3 * Hour), ct, middle);
        // Under a permanent root the non-permanent ancestors above a job decide.
        var permanent = await SeedAsync(
            TestNamespaceId,
            await DefinitionAsync(TestNamespaceId, ct, "slot-def"),
            JobStatusCode.Idle,
            null,
            ct,
            kind: JobKindCode.Permanent
        );
        var parent = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, cutoff, ct, permanent);
        var child = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, cutoff - (2 * Hour), ct, parent);

        await DrainAsync(TestNamespaceId, ct, cutoff);

        Assert.Equal(
            new[] { root.Id, middle.Id, leaf.Id, permanent.Id, parent.Id, child.Id }.Order(),
            await JobsOfAsync(TestNamespaceId, ct)
        );
    }

    [Fact(DisplayName = "A finished child whose parent row is gone goes on its own retention, as it always did")]
    public async Task A_child_whose_parent_row_is_gone_goes_on_its_own_retention()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var parent = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Suspended, null, ct);
        await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct, parent);
        // Lineage carries no foreign key, so a parent removed by hand leaves its child's parent and root ids dangling.
        await Db.ExecuteRawAsync("DELETE FROM {schema}.jobs_state WHERE job_id = @p_id", ct, ("@p_id", parent.Id));
        await Db.ExecuteRawAsync("DELETE FROM {schema}.jobs WHERE job_id = @p_id", ct, ("@p_id", parent.Id));

        await DrainAsync(TestNamespaceId, ct);

        Assert.Empty(await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "Under a permanent root its direct child stays while deeper descendants drain once their ancestors are due")]
    public async Task Under_a_permanent_root_the_direct_parent_decides()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var permanent = await SeedAsync(
            TestNamespaceId,
            await DefinitionAsync(TestNamespaceId, ct, "slot-def"),
            JobStatusCode.Idle,
            null,
            ct,
            kind: JobKindCode.Permanent
        );
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var child = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, permanent);
        await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, child);

        await DrainAsync(TestNamespaceId, ct);

        // The grandchild goes once the child above it is due; the child stays as long as the permanent job.
        Assert.Equal(new[] { permanent.Id, child.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "An unfinished or undue ancestor under a permanent root keeps deeper expired descendants until it is due")]
    public async Task An_unfinished_or_undue_ancestor_under_a_permanent_root_keeps_deeper_descendants()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var permanent = await SeedAsync(
            TestNamespaceId,
            await DefinitionAsync(TestNamespaceId, ct, "slot-def"),
            JobStatusCode.Idle,
            null,
            ct,
            kind: JobKindCode.Permanent
        );
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var waiting = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Suspended, null, ct, permanent);
        var waitingMiddle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, waiting);
        var waitingLeaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, waitingMiddle);
        var undue = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now + (24 * Hour), ct, permanent);
        var undueMiddle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, undue);
        var undueLeaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, undueMiddle);

        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(
            new[] { permanent.Id, waiting.Id, waitingMiddle.Id, waitingLeaf.Id, undue.Id, undueMiddle.Id, undueLeaf.Id }.Order(),
            await JobsOfAsync(TestNamespaceId, ct)
        );

        // Once both non-permanent ancestors finish and become due, their deeper subtrees drain while direct children stay under the permanent job.
        await FinishAsync(waiting, now - Hour, ct);
        await FinishAsync(undue, now - Hour, ct);
        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(new[] { permanent.Id, waiting.Id, undue.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "An unfinished or undue middle ancestor keeps deeper expired descendants even when the root is due")]
    public async Task An_unfinished_or_undue_middle_ancestor_keeps_deeper_descendants()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var waitingRoot = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);
        var waiting = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Suspended, null, ct, waitingRoot);
        var waitingMiddle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, waiting);
        var waitingLeaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, waitingMiddle);
        var undueRoot = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);
        var undue = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now + (24 * Hour), ct, undueRoot);
        var undueMiddle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, undue);
        var undueLeaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, undueMiddle);

        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(
            new[]
            {
                waitingRoot.Id,
                waiting.Id,
                waitingMiddle.Id,
                waitingLeaf.Id,
                undueRoot.Id,
                undue.Id,
                undueMiddle.Id,
                undueLeaf.Id,
            }.Order(),
            await JobsOfAsync(TestNamespaceId, ct)
        );

        await FinishAsync(waiting, now - Hour, ct);
        await FinishAsync(undue, now - Hour, ct);
        await DrainAsync(TestNamespaceId, ct);
        Assert.Empty(await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "A surviving unfinished root still keeps its deeper expired descendants across a missing middle row")]
    public async Task A_surviving_root_keeps_descendants_across_a_missing_middle_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var root = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Suspended, null, ct);
        var missing = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, root);
        var middle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, missing);
        var leaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, middle);
        await Db.ExecuteRawAsync("DELETE FROM {schema}.jobs_state WHERE job_id = @p_id", ct, ("@p_id", missing.Id));
        await Db.ExecuteRawAsync("DELETE FROM {schema}.jobs WHERE job_id = @p_id", ct, ("@p_id", missing.Id));

        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(new[] { root.Id, middle.Id, leaf.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));

        await FinishAsync(root, now - Hour, ct);
        await DrainAsync(TestNamespaceId, ct);
        Assert.Empty(await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "A per-occurrence root keeps its tree until it has finished and is due, like any root")]
    public async Task A_per_occurrence_root_keeps_its_tree()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        await ScheduleTestOps.RegisterAsync(
            Services,
            [
                new DefinitionSchedules(
                    NamespaceId: TestNamespaceId,
                    DefinitionId: definition,
                    InputFormatId: 0,
                    Input: ReadOnlyMemory<byte>.Empty,
                    ScheduledDelivery: ScheduledDeliveryCode.PerOccurrence,
                    Schedules:
                    [
                        new SlotSchedule(
                            Unique("hourly"),
                            "0 * * * *",
                            null,
                            MisfireStrategyCode.Skip,
                            ScheduleExpressionKindCode.Cron,
                            null,
                            now + (6 * Hour)
                        ),
                    ]
                ),
            ],
            ct
        );
        var schedule = (await Db.From<ScheduleEntity>().Where(s => s.DefinitionId == definition).SingleOrDefaultAsync(ct))!;
        Assert.Null(schedule.JobId);
        var root = await SeedAsync(
            TestNamespaceId,
            definition,
            JobStatusCode.Suspended,
            null,
            ct,
            kind: JobKindCode.Occurrence,
            scheduleId: schedule.Id
        );
        var middle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, root);
        await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, middle);

        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(3, (await JobsOfAsync(TestNamespaceId, ct)).Count);

        await FinishAsync(root, now - Hour, ct);
        await DrainAsync(TestNamespaceId, ct);
        Assert.Empty(await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "A root in another namespace keeps its descendants until it has finished and is due")]
    public async Task A_root_in_another_namespace_keeps_its_descendants()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var rootNamespace = await Seeder.SeedJobNamespaceAsync(Unique("root-ns"), ct: ct);
        var root = await SeedAsync(rootNamespace, await DefinitionAsync(rootNamespace, ct), JobStatusCode.Suspended, null, ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var middle = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, root);
        var leaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, middle);

        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(new[] { middle.Id, leaf.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));

        // Each namespace's sweep deletes its own jobs, so the root goes in its own namespace's.
        await FinishAsync(root, now - Hour, ct);
        await DrainAsync(TestNamespaceId, ct);
        Assert.Empty(await JobsOfAsync(TestNamespaceId, ct));
        Assert.Equal(new[] { root.Id }, await JobsOfAsync(rootNamespace, ct));

        await DrainAsync(rootNamespace, ct);
        Assert.Empty(await JobsOfAsync(rootNamespace, ct));
    }

    [Fact(DisplayName = "A root restarted while its tree drains keeps every descendant the sweep has not reached")]
    public async Task A_root_restarted_mid_drain_keeps_the_rest_of_its_tree()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        var root = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);
        var first = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, root);
        var second = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, root);
        var gone = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (4 * Hour), ct, first);
        var reached = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (3 * Hour), ct, second);

        // One job a batch, oldest first: the sweep has removed one leaf when the root is restarted.
        var walked = await WalkAsync(TestNamespaceId, batchSize: 1, after: null, ct);
        Assert.Equal(1, walked.Purged);
        var restart = await Services.GetRequiredService<IJobs>().RestartAsync(JobLookup.ById(root.Id), ct: ct);
        Assert.Equal(ControlAction.Applied, restart.Action);
        await DrainAsync(TestNamespaceId, ct);

        Assert.Equal(new[] { root.Id, first.Id, second.Id, reached.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));
        Assert.DoesNotContain(gone.Id, await JobsOfAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "A hand-edited parent cycle terminates and still honours an unfinished member")]
    public async Task A_parent_cycle_terminates_and_honours_unfinished_members()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = await NowAsync(ct);
        var definition = await DefinitionAsync(TestNamespaceId, ct);
        // The cycle sits under a finished, due root so lineage_root_job_id cannot keep leaf on its own.
        var dueRoot = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);
        var first = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Suspended, null, ct, dueRoot);
        var second = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct, first);
        var leaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, second);
        await Db.From<JobEntity>().Where(j => j.Id == first.Id).UpdateOnlyAsync(() => new JobEntity { ParentJobId = second.Id }, ct);

        var selfLoop = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - Hour, ct);
        var selfLeaf = await SeedAsync(TestNamespaceId, definition, JobStatusCode.Succeeded, now - (2 * Hour), ct, selfLoop);
        await Db.From<JobEntity>().Where(j => j.Id == selfLoop.Id).UpdateOnlyAsync(() => new JobEntity { ParentJobId = selfLoop.Id }, ct);

        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(new[] { first.Id, second.Id, leaf.Id, selfLoop.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));
        Assert.DoesNotContain(selfLeaf.Id, await JobsOfAsync(TestNamespaceId, ct));

        await FinishAsync(first, now - Hour, ct);
        await DrainAsync(TestNamespaceId, ct);
        Assert.Equal(new[] { first.Id, second.Id, selfLoop.Id }.Order(), await JobsOfAsync(TestNamespaceId, ct));
    }

    /// <summary>A job's place in its tree: its own id and its root's, which a root's children carry.</summary>
    private readonly record struct Node(long Id, long Root);

    // A job as its two rows, with a chosen status and retention date: the walk reads nothing else.
    private async Task<Node> SeedAsync(
        int ns,
        int definition,
        JobStatusCode status,
        DateTime? retentionUntilUtc,
        CancellationToken ct,
        Node? parent = null,
        JobKindCode kind = JobKindCode.Ordinary,
        int? scheduleId = null
    )
    {
        var jobId = await Db.From<JobEntity>()
            .InsertAsync<long>(
                new JobEntity
                {
                    JobRef = JobRef.New().Value,
                    Kind = kind,
                    NamespaceId = ns,
                    DefinitionId = definition,
                    ParentJobId = parent?.Id,
                    LineageRootJobId = parent?.Root,
                    ScheduleId = scheduleId,
                    InputFormatId = 1,
                    Input = [0],
                    EventRecording = EventRecordingCode.Failures,
                },
                ct
            );
        await Db.From<JobStateEntity>()
            .InsertAsync<long>(
                new JobStateEntity
                {
                    Id = jobId,
                    NamespaceId = ns,
                    Status = status,
                    Priority = JobPriorityCode.Normal,
                    ExecutionNumber = 1,
                    RetentionUntilUtc = retentionUntilUtc,
                },
                ct
            );
        return new Node(jobId, parent?.Root ?? jobId);
    }

    private Task FinishAsync(Node job, DateTime retentionUntilUtc, CancellationToken ct) =>
        Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, retention_until_utc = @p_until WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)JobStatusCode.Succeeded),
            ("@p_until", retentionUntilUtc),
            ("@p_id", job.Id)
        );

    private Task<int> DefinitionAsync(int ns, CancellationToken ct, string name = "tree-def") =>
        Seeder.SeedJobDefinitionAsync(ns, Unique(name), ct: ct);

    // Whole walks until one deletes nothing: a walk takes a tree's leaves, so each level goes on a walk of its own.
    private async Task DrainAsync(int ns, CancellationToken ct, DateTime? cutoffUtc = null)
    {
        for (var walk = 0; walk < 10; walk++)
        {
            var purged = 0;
            RetentionCursor? cursor = null;
            do
            {
                var batch = await WalkAsync(ns, batchSize: 100, cursor, ct, cutoffUtc);
                purged += batch.Purged;
                cursor = batch.Next;
            } while (cursor is not null);

            if (purged == 0)
            {
                return;
            }
        }

        Assert.Fail("ten walks still deleted jobs, more than any tree here has levels");
    }

    private async Task<PurgeExpiredJobsResponse> WalkAsync(
        int ns,
        int batchSize,
        RetentionCursor? after,
        CancellationToken ct,
        DateTime? cutoffUtc = null
    ) =>
        await Services
            .GetRequiredService<MaintenanceOperations>()
            .PurgeExpiredJobsAsync(new PurgeExpiredJobsCommand(ns, cutoffUtc ?? (await NowAsync(ct)).AddMinutes(1), batchSize, after), ct);

    // The database clock to the whole second, so a seeded retention date reads back as it was written on every provider.
    private async Task<DateTime> NowAsync(CancellationToken ct)
    {
        var now = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }

    private async Task<List<long>> JobsOfAsync(int ns, CancellationToken ct) =>
        [.. (await Db.From<JobEntity>().Where(j => j.NamespaceId == ns).ToListAsync(ct)).Select(j => j.Id).Order()];
}
