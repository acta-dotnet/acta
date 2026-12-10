using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for child jobs: <c>ctx.EnqueueChildAsync</c> enqueues a name-deduped child through the
/// shared enqueue path, a terminal child raises a durable <c>sys.child.{ref}</c> latch on its parent
/// (releasing a Suspended parent), waits return the child's <see cref="JobOutcome"/>, and cancel
/// cascades to the non-terminal descendant subtree.
/// </summary>
[ConformanceSpec(
    "child-jobs.start-wait-cascade",
    "Child jobs start deduped, join on completion latches, and cancel cascades",
    Area = "ChildJobs",
    Contract = "EnqueueChildAsync dedupes by name per parent and a terminal child's durable latch releases a waiting parent while cancel cascades to the live subtree."
)]
[Deploys(
    "echo",
    "job-child-echo",
    "job-child-fail",
    "job-parent-cancel-self",
    "job-parent-fire-and-forget",
    "job-parent-many",
    "job-parent-map-typed",
    "job-parent-of-failing-child",
    "job-parent-of-restarted-child",
    "job-parent-one",
    "job-wait-signal",
    "old-then-failing-probe"
)]
public sealed class ChildJobSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ChildJobSpec>>
{
    [Fact(DisplayName = "A terminal child sets a durable sys.child latch that releases the Suspended parent, which reads the child result")]
    public async Task Parent_starts_child_waits_on_latch_and_reads_result()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(JobStatusCode.Suspended, (await ReadJobAsync(parent.JobId, ct)).Status);

        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));
        Assert.Equal("echo", child.IdempotencyKey);
        Assert.Equal(parent.JobId, child.LineageRootJobId);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));

        var released = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Ready, released.Status);
        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal(RaiseChildLatch.Name(child.JobRef), latch.CheckpointName);
        Assert.Equal(CheckpointStatusCode.Set, latch.Status);
        Assert.Equal(1, await CountEventsAsync(parent.JobId, EventCode.JobSignalRaised, ct));
        Assert.Equal(1, await CountEventsAsync(parent.JobId, EventCode.JobResumed, ct));

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.Equal(42, (await Jobs.GetResultAsync<ChildEchoResult>(parent, ct)).Doubled);
    }

    [Fact(DisplayName = "A late latch raise for an outcome the child no longer holds leaves the newer outcome on the parent")]
    public async Task A_stale_latch_raise_does_not_overwrite_a_newer_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));

        // A cancel committed, the child was restarted and succeeded, and only then does the cancel's follow-up raise.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));
        var landed = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        var signals = Services.GetRequiredService<SignalsOperations>();
        Assert.False(await RaiseChildLatch.Run(signals, child.JobRef, parent.JobId, JobStatusCode.Cancelled, ct));

        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal(CheckpointStatusCode.Set, latch.Status);
        Assert.Equal(landed.Version, latch.Version);
        Assert.Equal(JobStatusCode.Succeeded, ChildOutcomeEnvelope.Parse(latch.Value!).Status);
    }

    [Fact(DisplayName = "A late latch raise after the child succeeded again names no execution, so the parent reads the newest result")]
    public async Task A_late_latch_raise_after_a_newer_success_leaves_the_newest_result()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));

        // A backstop read the child's first success; the child was restarted, which clears that result, and succeeded
        // again before the backstop's raise lands.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(child.Id), ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));
        await RaiseChildLatch.Run(
            Services.GetRequiredService<SignalsOperations>(),
            child.JobRef,
            parent.JobId,
            JobStatusCode.Succeeded,
            ct
        );

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(42, (await Jobs.GetResultAsync<ChildEchoResult>(parent, ct)).Doubled);
        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Null(ChildOutcomeEnvelope.Parse(latch.Value!).ExecutionNumber);
    }

    [Fact(DisplayName = "Child start is replay-deduped by name per parent")]
    public async Task Child_start_is_replay_deduped_by_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        // Force a replay while the child is still pending: the re-run EnqueueChildAsync must dedupe.
        await SetJobStatusReadyAsync(Db, parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        Assert.Single(await ReadChildrenAsync(parent.JobId, ct));
    }

    [Fact(DisplayName = "WaitChildAsync returns an outcome record and never throws on child failure")]
    public async Task Failed_child_returns_outcome_record_and_envelope_round_trips()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-of-failing-child", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(child.Id, ct));

        // The parent's wait never throws: it returns the outcome (terminal status only), which the parent
        // stores as its own result, round-tripping the SQL-built JSON envelope through the parser.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);

        var outcome = await Jobs.GetResultAsync<ChildOutcomeEntry>(parent, ct);
        Assert.Equal(child.Id, outcome.ChildJobId);
        Assert.Equal(JobStatusCode.Failed, outcome.Status);
        Assert.False(outcome.Succeeded);

        // The landing wrote the child's own message into the envelope, quotes and non-ASCII letters intact.
        Assert.Equal("child says no \"thanks\" äß", outcome.FailureMessage);
    }

    [Fact(DisplayName = "WaitChildrenAsync waits for all children in any completion order, woken only by the child it waits on")]
    public async Task Join_waits_for_all_children_in_any_completion_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-many", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var children = await ReadChildrenAsync(parent.JobId, ct);
        Assert.Equal(3, children.Count);

        // The parent waits on its first child, a. Another child landing records its outcome and leaves the parent
        // suspended: a child the parent does not wait on costs it no execution.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(children.Single(j => j.IdempotencyKey == "c").Id, ct));
        var waiting = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Suspended, waiting.Status);
        Assert.Equal(1, waiting.JobState.ExecutionNumber);

        // a releases it; it replays past c, whose outcome is already there, and waits on b, which releases it again.
        foreach (var key in (string[])["a", "b"])
        {
            Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(children.Single(j => j.IdempotencyKey == key).Id, ct));
            Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(parent.JobId, ct)).Status);
            await Runtime.RunOnceAsync(parent, ct);
        }

        var joined = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Succeeded, joined.Status);
        Assert.Equal(3, joined.JobState.ExecutionNumber);
        Assert.Equal(12, (await Jobs.GetResultAsync<ChildEchoResult>(parent, ct)).Doubled);
    }

    [Fact(DisplayName = "Operator cancel cascades to the non-terminal descendant subtree with reason ParentCancelled")]
    public async Task Operator_cancel_cascades_to_the_live_subtree_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(root, ct));

        // Attach descendants through the public ParentId wire: a 3-level chain, plus a finished child
        // that itself has a live grandchild, so the walk must pass through the terminal node.
        var child = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None, IdempotencyKey: "held", ParentJobId: root.JobId),
            ct
        );
        var grandchild = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None, IdempotencyKey: "held", ParentJobId: child.JobId),
            ct
        );
        var done = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(
                TestNamespace,
                "job-child-echo",
                JobPayload.Json(new ChildEcho(1)),
                IdempotencyKey: "done",
                ParentJobId: root.JobId
            ),
            ct
        );
        var behindDone = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None, IdempotencyKey: "held", ParentJobId: done.JobId),
            ct
        );
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(done, ct));

        var cancel = await Jobs.CancelAsync(root, "stop the job tree", ct: ct);
        Assert.Equal(ControlAction.Applied, cancel.Action);

        var rootJob = await ReadJobAsync(root.JobId, ct);
        Assert.Equal(JobStatusCode.Cancelled, rootJob.Status);
        var rootCancelEvent = await ReadLatestEventAsync(root.JobId, EventCode.JobCancelled, ct);
        // The operator's code implies its reason, so the root's cancel writes none; only the cascade names one.
        Assert.Null(EventDetail(rootCancelEvent, "reason"));

        foreach (var descendantId in (long[])[child.JobId, grandchild.JobId, behindDone.JobId])
        {
            var descendant = await ReadJobAsync(descendantId, ct);
            Assert.Equal(JobStatusCode.Cancelled, descendant.Status);
            var descendantCancelEvent = await ReadLatestEventAsync(descendantId, EventCode.JobCancelled, ct);
            Assert.Equal(EventReason.ParentCancelled, EventDetail(descendantCancelEvent, "reason"));
            Assert.Equal("Ancestor job cancelled.", descendantCancelEvent.EventMessage);
            Assert.Equal(1, await CountEventsAsync(descendantId, EventCode.JobCancelled, ct));
        }

        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(done.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A handler self-cancel cascades to its children with reason ParentCancelled")]
    public async Task Handler_cancel_cascades_to_children()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-cancel-self", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));

        var parentJob = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Cancelled, parentJob.Status);
        var parentCancelEvent = await ReadLatestEventAsync(parent.JobId, EventCode.JobCancelled, ct);
        Assert.Equal(EventReason.HandlerCancelled, EventDetail(parentCancelEvent, "reason"));

        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));
        Assert.Equal(JobStatusCode.Cancelled, child.Status);
        var childCancelEvent = await ReadLatestEventAsync(child.Id, EventCode.JobCancelled, ct);
        Assert.Equal(EventReason.ParentCancelled, EventDetail(childCancelEvent, "reason"));
        Assert.Equal("Ancestor job cancelled.", childCancelEvent.EventMessage);
    }

    [Fact(DisplayName = "Parent completion never cascades, and a child that lands afterwards records its outcome on the finished parent")]
    public async Task Parent_completion_never_cascades_and_a_late_child_records_its_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-fire-and-forget", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);

        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));
        Assert.Equal(JobStatusCode.Ready, child.Status);

        // The orphaned child still runs. Its outcome is recorded on the finished parent, which a restart would read,
        // and the parent stays as it is.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(child.Id, ct)).Status);
        var finished = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Succeeded, finished.Status);
        Assert.Equal(1, finished.JobState.ExecutionNumber);
        var latch = Assert.Single(await ReadSignalsAsync(parent.JobId, ct));
        Assert.Equal(RaiseChildLatch.Name(child.JobRef), latch.CheckpointName);
        Assert.Equal(CheckpointStatusCode.Set, latch.Status);
        Assert.Equal(1, await CountEventsAsync(parent.JobId, EventCode.JobSignalRaised, ct));
        Assert.Equal(0, await CountEventsAsync(parent.JobId, EventCode.JobResumed, ct));
    }

    [Fact(DisplayName = "A terminal parent rejects new children")]
    public async Task Terminal_parent_rejects_new_children()
    {
        var ct = TestContext.Current.CancellationToken;
        var done = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(1))), ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(done, ct));

        var refused = await Assert.ThrowsAsync<EnqueueRejectedException>(async () =>
            await Jobs.EnqueueAsync(
                new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(2)), ParentJobId: done.JobId),
                ct
            )
        );
        Assert.Equal(EnqueueRejectionReason.ParentUnavailable, refused.Reason);
    }

    [Fact(DisplayName = "User signals cannot use the reserved sys.child latch namespace")]
    public async Task User_signals_cannot_use_the_child_latch_namespace()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);

        await Assert.ThrowsAsync<ArgumentException>(async () => await Jobs.RaiseSignalAsync(job, "sys.child.1", JobPayload.None, ct: ct));
    }

    [Fact(DisplayName = "Reclaim exhausting a child's budget reports the pair whose latch raise releases the waiting parent")]
    public async Task Reclaim_exhaustion_of_a_child_releases_the_waiting_parent()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));

        var dialect = Services.GetRequiredService<ISqlDialect>();
        var workerId = await WorkerIdAsync(ns, ct);
        int maxAttempts;
        {
            var def = await Db.From<DefinitionEntity>()
                .Where(d => d.NamespaceId == ns && d.DefinitionName == "job-child-echo")
                .SingleOrDefaultAsync(ct);
            maxAttempts = def!.MaxAttempts;
        }

        // Burn the child's whole budget through lost started attempts; the final reclaim lands it Failed
        // and reports the (child, parent) pair, whose raise (RecoveryPass's follow-up in production)
        // must release the parent, or the parent would hang forever.
        var failed = new List<(Guid ChildJobRef, long ParentJobId)>();
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            await ChaosSpecHelpers.StrandExecutingAsync(Services, ns, workerId, child.Id, ct);
            var reclaim = await RecoverySweep.ReclaimAtLeastOneAsync(Services, ns, ct);
            Assert.Equal(1, reclaim.Reclaimed);
            failed.AddRange(reclaim.FailedChildren);
        }

        var (childRef, parentId) = Assert.Single(failed);
        Assert.Equal(child.JobRef, childRef);
        Assert.Equal(parent.JobId, parentId);
        Assert.True(
            await RaiseChildLatch.Run(Services.GetRequiredService<SignalsOperations>(), childRef, parentId, JobStatusCode.Failed, ct)
        );

        Assert.Equal(JobStatusCode.Failed, (await ReadJobAsync(child.Id, ct)).Status);
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.Equal(CheckpointStatusCode.Set, Assert.Single(await ReadSignalsAsync(parent.JobId, ct)).Status);
    }

    [Fact(DisplayName = "The maintenance sweep re-raises a stale latch lost to a crash and releases the parent")]
    public async Task Maintenance_sweep_re_raises_a_stale_latch()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));

        // Simulate a raise lost to a crash: the child lands terminal without its latch being set.
        await SetJobStatusAsync(Db, child.Id, 220, ct);

        var latch = Assert.Single(
            (await Services.GetRequiredService<ExecutionOperations>().ListStaleJobChildLatchesAsync(ns, ct)).Latches,
            l => l.ParentJobId == parent.JobId
        );
        Assert.Equal(child.JobRef, latch.ChildJobRef);
        Assert.Equal(JobStatusCode.Cancelled, latch.ChildStatus);

        Assert.True(
            await RaiseChildLatch.Run(
                Services.GetRequiredService<SignalsOperations>(),
                latch.ChildJobRef,
                latch.ParentJobId,
                latch.ChildStatus!.Value,
                ct
            )
        );
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.DoesNotContain((await Services.GetRequiredService<ExecutionOperations>().ListStaleJobChildLatchesAsync(ns, ct)).Latches, l =>
            l.ParentJobId == parent.JobId
        );
    }

    [Fact(DisplayName = "Concurrent cancel and child completions converge with the whole tree terminal and no error")]
    public async Task Concurrent_cancel_and_child_completions_converge()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(root, ct));

        var children = new EnqueueJobResponse[5];
        for (var i = 0; i < children.Length; i++)
        {
            children[i] = await Jobs.EnqueueAsync(
                new EnqueueJobRequest(
                    TestNamespace,
                    "job-child-echo",
                    JobPayload.Json(new ChildEcho(i)),
                    IdempotencyKey: $"c{i}",
                    ParentJobId: root.JobId
                ),
                ct
            );
        }

        // Race the cascade against in-flight completions: every interleaving must converge with the
        // whole tree terminal and no surfaced error. Single-row cancel transactions plus the store's
        // bounded deadlock retry recover the claim-vs-cancel index lock race under load.
        var runs = children.Select(c => Task.Run(() => Runtime.RunOnceAsync(c.JobId, ct), ct)).ToArray();
        var cancel = Task.Run(async () => Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(root, ct: ct)).Action), ct);
        await Task.WhenAll([.. runs, cancel]);

        Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(root.JobId, ct)).Status);
        foreach (var child in children)
        {
            var job = await ReadJobAsync(child.JobId, ct);
            Assert.True(job.Status is JobStatusCode.Succeeded or JobStatusCode.Cancelled, $"child {child.JobId} ended {job.Status}");
        }
    }

    [Fact(
        DisplayName = "A typed child call whose child was restarted waits again without a charged failure, and reads the outcome of the child's next landing"
    )]
    public async Task Typed_child_call_waits_again_after_a_restart_and_reads_the_next_landing()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-of-restarted-child", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await ReadChildrenAsync(parent.JobId, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));

        // The parent is held while an operator restarts the child that answered "old", which takes that answer back.
        Assert.Equal(ControlAction.Applied, (await Jobs.PauseAsync(parent, ct: ct)).Action);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(new JobRef(child.JobRef), ct: ct)).Action);
        Assert.Equal(CheckpointStatusCode.Pending, Assert.Single(await ReadSignalsAsync(parent.JobId, ct)).Status);
        Assert.Equal(ControlAction.Applied, (await Jobs.ResumeAsync(parent, ct: ct)).Action);

        // One attempt is all the parent has, and its replay spends none of it: it waits for the child again.
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var waiting = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Suspended, waiting.Status);
        Assert.Equal(0, waiting.FailureCount);

        // The child's second execution fails for good; that landing releases the parent, which fails on what it reads.
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(child.Id, ct));
        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(parent, ct));
        Assert.False((await Jobs.TryGetResultAsync<string>(parent, ct)).Found);
        Assert.Contains("The second execution fails", await ExecutionFailureMessageAsync(parent.JobId, ct), StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A map of generated calls gives every child its configure and answers each child's typed result")]
    public async Task A_map_of_calls_configures_children_and_answers_typed_results()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-map-typed", JobPayload.None), ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var children = await ReadChildrenAsync(parent.JobId, ct);
        Assert.Equal("echo/1,echo/2,echo/3", string.Join(",", children.Select(child => child.IdempotencyKey).Order()));
        Assert.All(children, child => Assert.Equal(JobPriorityCode.High, child.Priority));
        foreach (var child in children)
        {
            Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));
        }

        Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(12, (await Jobs.GetResultAsync<ChildEchoResult>(parent, ct)).Doubled);
    }

    private async Task<string> ExecutionFailureMessageAsync(long jobId, CancellationToken ct)
    {
        var finished = await Db.From<EventEntity>()
            .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId && e.EventCode == EventCode.JobFailed)
            .SingleOrDefaultAsync(ct);
        Assert.NotNull(finished);
        return finished!.EventMessage ?? "";
    }

    private async Task<IReadOnlyList<TestJobRow>> ReadChildrenAsync(long parentId, CancellationToken ct)
    {
        var children = await Db.From<JobEntity>().Where(j => j.ParentJobId == parentId).ToListAsync(ct);
        var rows = new List<TestJobRow>(children.Count);
        foreach (var child in children)
        {
            rows.Add(await ReadJobAsync(child.Id, ct));
        }

        return rows;
    }

    private async Task<int> WorkerIdAsync(int ns, CancellationToken ct)
    {
        var worker = await Db.From<WorkerEntity>().Where(w => w.NamespaceId == ns).SingleOrDefaultAsync(ct);
        Assert.NotNull(worker);
        return worker!.Id;
    }

    private static Task SetJobStatusReadyAsync(IDbSession db, long jobId, CancellationToken ct) =>
        SetJobStatusAsync(db, jobId, (byte)JobStatusCode.Ready, ct);

    private static Task SetJobStatusAsync(IDbSession db, long jobId, int statusCode, CancellationToken ct) =>
        db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, next_run_at_utc = @p_now WHERE job_id = @p_id",
            ct,
            ("@p_status", statusCode),
            ("@p_now", DateTime.UtcNow.AddMinutes(-1)),
            ("@p_id", jobId)
        );
}
