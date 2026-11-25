using System.Globalization;
using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Conformance for bounded group waits: one absolute deadline is stored for the whole group and reused
/// by every child and every replay, so the budget never restarts. An expired group cancels only its
/// unfinished members and their subtrees in one pass, leaves children outside the group alone, and
/// always leaves the parent running.
/// </summary>
[ConformanceSpec(
    "child-jobs.group-wait-timeout",
    "A bounded group wait spends one stored deadline across every child and replay",
    Area = "ChildJobs",
    Contract = "A bounded group wait spends one stored deadline across all children and replays, and on expiry cancels only its unfinished members, all in one pass."
)]
[Deploys(
    "job-child-echo",
    "job-child-group-hold",
    "job-child-quick",
    "job-child-with-grandchild",
    "job-parent-call-child-bounded",
    "job-parent-join-children",
    "job-parent-join-children-subtree",
    "job-parent-join-children-unbounded",
    "job-parent-map-bounded",
    "job-parent-one",
    "job-parent-re-wait-same-group",
    "job-parent-two-groups",
    "job-wait-signal"
)]
public sealed class ChildGroupTimeoutSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ChildGroupTimeoutSpec>>
{
    [Fact(DisplayName = "A group that finishes before its deadline returns what the unbounded form returns")]
    public async Task Group_before_the_deadline_matches_the_unbounded_form()
    {
        var ct = TestContext.Current.CancellationToken;
        var bounded = await StartGroupParentAsync("job-parent-join-children", ["job-child-quick", "job-child-quick"], ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(bounded, ct));

        // Exactly one deadline checkpoint for the whole group, whatever the group holds.
        var deadline = Assert.Single(await ReadDeadlineCheckpointsAsync(bounded.JobId, ct));
        Assert.Equal(JobPayloadFormat.Json.Id, deadline.ValueFormatId);

        await RunChildrenAsync(bounded.JobId, RunOnceStatus.Completed, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(bounded, ct));

        var unbounded = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(
                TestNamespace,
                "job-parent-join-children-unbounded",
                JobPayload.Json(new UnboundedChildGroupStart(["job-child-quick", "job-child-quick"]))
            ),
            ct
        );
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(unbounded, ct));
        await RunChildrenAsync(unbounded.JobId, RunOnceStatus.Completed, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(unbounded, ct));

        // Same statuses, same order, same flags: the bound is invisible when nothing runs out of time.
        var boundedReport = await Jobs.GetResultAsync<ChildGroupReport>(bounded, ct);
        var unboundedReport = await Jobs.GetResultAsync<ChildGroupReport>(unbounded, ct);
        Assert.False(boundedReport.TimedOut);
        Assert.True(boundedReport.Succeeded);
        Assert.Equal(
            unboundedReport.Children.Select(c => (c.Status, c.TimedOut, c.Succeeded)),
            boundedReport.Children.Select(c => (c.Status, c.TimedOut, c.Succeeded))
        );
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(bounded.JobId, ct)).Status);
        Assert.Equal(0, await CountReasonAsync(bounded.JobId, EventReason.WaitTimedOut, ct));
        Assert.Empty(await ReadDeadlineCheckpointsAsync(unbounded.JobId, ct));
    }

    [Fact(DisplayName = "An expired group cancels its unfinished member's subtree and spares the child it never awaited")]
    public async Task Expired_group_cancels_only_the_unfinished_members()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-join-children-subtree", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        var children = await ChildIdsAsync(parent.JobId, ct);
        var deep = children["deep"];
        var quick = children["quick"];
        var sibling = children["sibling"];
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(deep, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(quick, ct));
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(sibling, ct));
        var grandchild = await OnlyChildAsync(deep, ct);

        await ExpireGroupWaitAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));

        // The parent is the one thing a group timeout must never touch.
        var parentJob = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Succeeded, parentJob.Status);
        Assert.Equal(0, parentJob.FailureCount);
        Assert.Equal(1, await CountVariableAsync(parent.JobId, "ran.after", ct));
        Assert.Equal(0, await CountEventsAsync(parent.JobId, EventCode.JobCancelled, ct));

        // The member that landed in time keeps its own outcome; the one that did not reports the timeout.
        var report = await Jobs.GetResultAsync<ChildGroupReport>(parent, ct);
        Assert.True(report.TimedOut);
        Assert.False(report.Succeeded);
        Assert.True(report.Children[0].TimedOut);
        Assert.Equal(deep, report.Children[0].ChildJobId);
        Assert.False(report.Children[1].TimedOut);
        Assert.True(report.Children[1].Succeeded);
        Assert.Equal(quick, report.Children[1].ChildJobId);

        foreach (var cancelledId in (long[])[deep, grandchild])
        {
            Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(cancelledId, ct)).Status);
            Assert.Equal(1, await CountEventsAsync(cancelledId, EventCode.JobCancelled, ct));
            Assert.Equal(
                EventReason.WaitTimedOut,
                EventDetail(await ReadLatestEventAsync(cancelledId, EventCode.JobCancelled, ct), "reason")
            );
        }

        // The sibling was started by the same parent but never joined the group, so nothing reaches it.
        Assert.Equal(JobStatusCode.Suspended, (await ReadJobAsync(sibling, ct)).Status);
        Assert.Equal(0, await CountEventsAsync(sibling, EventCode.JobCancelled, ct));
    }

    [Fact(DisplayName = "A crash replay reuses the stored group deadline byte for byte and extends no checkpoint")]
    public async Task Replay_reuses_the_stored_group_deadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartGroupParentAsync("job-parent-join-children", ["job-wait-signal", "job-wait-signal"], ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        var firstLatch = Assert.Single(await ReadLatchesAsync(parent.JobId, ct));

        // Spend most of the budget, so a replay that recomputed the deadline instead of reading it back
        // would arm the next member 30 minutes out rather than inside this minute.
        var deadlineAtUtc = DateTime.UtcNow.AddSeconds(60);
        await SetGroupDeadlineAsync(parent.JobId, deadlineAtUtc, ct);
        var stored = Assert.Single(await ReadDeadlineCheckpointsAsync(parent.JobId, ct));

        // Crash-replay the parent from the top, twice, with a member landing in between so the second
        // replay has to arm a checkpoint no earlier pass touched.
        await SetJobStatusReadyAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        await CompleteHeldChildAsync(firstLatch.CheckpointName, ct);
        await SetJobStatusReadyAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        // Byte-identical and unversioned: the replays read the deadline back, they never rewrote it.
        var replayed = Assert.Single(await ReadDeadlineCheckpointsAsync(parent.JobId, ct));
        Assert.Equal(stored.Value, replayed.Value);
        Assert.Equal(stored.Version, replayed.Version);

        // The checkpoint armed before the budget was spent keeps its own due, and the one armed after the
        // replays is due at the deadline as it now stands.
        var latches = await ReadLatchesAsync(parent.JobId, ct);
        Assert.Equal(2, latches.Count);
        Assert.Equal(firstLatch.DueAtUtc, latches.Single(l => l.CheckpointName == firstLatch.CheckpointName).DueAtUtc);
        AssertDueAtGroupDeadline(latches.Single(l => l.CheckpointName != firstLatch.CheckpointName), deadlineAtUtc);
    }

    [Fact(DisplayName = "A member armed on a subsequent pass is due at the group deadline, not a full bound from its own arm")]
    public async Task Duration_does_not_restart_for_a_member_armed_after_the_first()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartGroupParentAsync("job-parent-join-children", ["job-wait-signal", "job-wait-signal"], ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        var first = Assert.Single(await ReadLatchesAsync(parent.JobId, ct));

        // Stand in for most of the budget having been spent: the stored deadline is now a minute out.
        // Without that the two arms would sit milliseconds apart and a restarting duration would be
        // indistinguishable from a counted-down one.
        var deadlineAtUtc = DateTime.UtcNow.AddSeconds(60);
        await SetGroupDeadlineAsync(parent.JobId, deadlineAtUtc, ct);

        await CompleteHeldChildAsync(first.CheckpointName, ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        var latches = await ReadLatchesAsync(parent.JobId, ct);
        var second = latches.Single(l => l.CheckpointName != first.CheckpointName);

        // The whole point of the slice: the second member's expiration lands on the group's instant
        // rather than a fresh 30 minutes from its own arm.
        AssertDueAtGroupDeadline(second, deadlineAtUtc);

        // The member armed first keeps the due it was armed with, even though the remaining time shrank
        // under it: a stored expiration is never rewritten, and both were derived from the same instant.
        Assert.Equal(first.DueAtUtc, latches.Single(l => l.CheckpointName == first.CheckpointName).DueAtUtc);
    }

    [Theory(DisplayName = "An expired group times out every member in one pass, however many were never armed")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(20)]
    public async Task An_expired_group_resolves_in_one_pass_whatever_its_size(int size)
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartGroupParentAsync("job-parent-join-children", [.. Enumerable.Repeat("job-wait-signal", size)], ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        // The first pass arms the first member and suspends; every other member is first reached after the deadline.
        var first = Assert.Single(await ReadLatchesAsync(parent.JobId, ct));
        await ExpireGroupWaitAsync(parent.JobId, ct);

        // One replay settles the group: a member first armed past the deadline is armed Expired and times out in the same
        // pass, so the parent overshoots its deadline by one claim whatever the group's size, not by one suspension a member.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        var parentJob = await ReadJobAsync(parent.JobId, ct);
        Assert.Equal(JobStatusCode.Succeeded, parentJob.Status);
        Assert.Equal(2, parentJob.ExecutionNumber);

        // Every member, the one armed before the expiry and those armed after it, carries the group's instant as its due.
        var deadlineAtUtc = DeadlineOf(Assert.Single(await ReadDeadlineCheckpointsAsync(parent.JobId, ct)));
        var latches = await ReadLatchesAsync(parent.JobId, ct);
        Assert.Equal(size, latches.Count);
        Assert.Contains(latches, l => l.CheckpointName == first.CheckpointName);
        Assert.All(latches, l =>
        {
            Assert.Equal(CheckpointStatusCode.Expired, l.Status);
            AssertDueAtGroupDeadline(l, deadlineAtUtc);
        });

        var report = await Jobs.GetResultAsync<ChildGroupReport>(parent, ct);
        Assert.True(report.TimedOut);
        Assert.Equal(size, report.Children.Count);
        Assert.All(report.Children, c => Assert.True(c.TimedOut));
        foreach (var member in (await ChildIdsAsync(parent.JobId, ct)).Values)
        {
            Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(member, ct)).Status);
        }
    }

    [Fact(DisplayName = "A replay over an expired group re-runs every member cancel as a no-op")]
    public async Task Replay_re_runs_the_group_cancel_as_a_no_op()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await StartGroupParentAsync("job-parent-join-children", ["job-wait-signal", "job-wait-signal"], ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        await ExpireGroupWaitAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));

        var members = (await ChildIdsAsync(parent.JobId, ct)).Values.ToArray();
        Assert.Equal(2, members.Length);
        foreach (var member in members)
        {
            Assert.Equal(1, await CountEventsAsync(member, EventCode.JobCancelled, ct));
        }

        // Crash-replay the whole handler over checkpoints that are already Expired: it re-derives the same
        // timeouts and re-runs the cancels, which must add nothing to the ledger.
        await SetJobStatusReadyAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        foreach (var member in members)
        {
            Assert.Equal(1, await CountEventsAsync(member, EventCode.JobCancelled, ct));
            Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(member, ct)).Status);
        }
        Assert.True((await Jobs.GetResultAsync<ChildGroupReport>(parent, ct)).TimedOut);
    }

    [Fact(DisplayName = "Two groups in one job keep separate deadlines and expire independently")]
    public async Task Two_groups_in_one_job_keep_separate_deadlines()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-two-groups", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        // Let the first group land, member by member, so the second group's deadline is derived only
        // once the first has resolved and both checkpoints are on the job at the same time.
        var members = await ChildIdsAsync(parent.JobId, ct);
        await CompleteHeldChildAsync(await ChildTimeoutSpec.ChildLatchNameAsync(Db, members["a0"], ct), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        await CompleteHeldChildAsync(await ChildTimeoutSpec.ChildLatchNameAsync(Db, members["a1"], ct), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        var checkpoints = await ReadDeadlineCheckpointsAsync(parent.JobId, ct);
        Assert.Equal(2, checkpoints.Count);
        Assert.Equal(2, checkpoints.Select(s => s.CheckpointName).Distinct(StringComparer.Ordinal).Count());

        // The second group did not inherit the first group's instant: it computed its own from its own
        // bound. The probe gives the two groups deliberately different durations (30 and 45 minutes), so
        // the instants are 15 minutes apart by construction and the assertion never depends on two DB
        // clock readings happening to differ. The gap can only exceed 15 minutes, never fall short: the
        // second deadline is derived from a clock reading no earlier than the first's.
        var deadlines = checkpoints.Select(DeadlineOf).ToArray();
        var secondCheckpoint = checkpoints.Single(s => DeadlineOf(s) == deadlines.Max());
        Assert.True(
            deadlines.Max() - deadlines.Min() >= TimeSpan.FromMinutes(15),
            $"the two groups are {deadlines.Max() - deadlines.Min()} apart, so the second reused the first group's deadline."
        );

        // Expiring the second group's checkpoint alone leaves the first group's stored instant untouched, and
        // the members that already landed keep their outcomes.
        var firstCheckpoint = checkpoints.Single(s => s.CheckpointName != secondCheckpoint.CheckpointName);
        await ExpireGroupWaitAsync(parent.JobId, secondCheckpoint.CheckpointName, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));

        var untouched = (await ReadDeadlineCheckpointsAsync(parent.JobId, ct)).Single(s =>
            s.CheckpointName == firstCheckpoint.CheckpointName
        );
        Assert.Equal(firstCheckpoint.Value, untouched.Value);

        var report = await Jobs.GetResultAsync<TwoGroupReport>(parent, ct);
        Assert.False(report.First.TimedOut);
        Assert.True(report.First.Succeeded);
        Assert.True(report.Second.TimedOut);
        foreach (var landed in (long[])[members["a0"], members["a1"]])
        {
            Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(landed, ct)).Status);
            Assert.Equal(0, await CountEventsAsync(landed, EventCode.JobCancelled, ct));
        }
        Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(members["b0"], ct)).Status);
    }

    [Fact(DisplayName = "Re-waiting the same children reuses the stored deadline and resolves off the latches")]
    public async Task Re_waiting_the_same_group_resolves_off_the_latches()
    {
        var ct = TestContext.Current.CancellationToken;

        var landed = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-re-wait-same-group", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(landed, ct));
        await CompleteHeldChildAsync(Assert.Single(await ReadLatchesAsync(landed.JobId, ct)).CheckpointName, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(landed, ct));

        // The same ids derive the same checkpoint, so the second wait spends a deadline stored for the first.
        // That is inert: a member resolves off its own latch, and a Set latch wins however stale the
        // group's instant has become.
        var reused = Assert.Single(await ReadDeadlineCheckpointsAsync(landed.JobId, ct));
        Assert.Equal(0, await CountReasonAsync(landed.JobId, EventReason.WaitTimedOut, ct));
        var landedReport = await Jobs.GetResultAsync<TwoGroupReport>(landed, ct);
        Assert.True(landedReport.First.Succeeded);
        Assert.True(landedReport.Second.Succeeded);
        Assert.Equal(landedReport.First.Children[0].ChildJobId, landedReport.Second.Children[0].ChildJobId);
        Assert.NotNull(reused.Value);

        var expired = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-re-wait-same-group", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(expired, ct));
        var member = await OnlyChildAsync(expired.JobId, ct);
        await ExpireGroupWaitAsync(expired.JobId, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(expired, ct));

        // The residual, asserted as the behaviour rather than worked around: a member the first wait
        // gave up on is still Expired when the second wait re-enters, so the re-wait reports TimedOut
        // again instead of buying the member a fresh budget. Deliberate. A handler wanting another
        // chance starts a replacement child, which is a different id and therefore a different group.
        var expiredReport = await Jobs.GetResultAsync<TwoGroupReport>(expired, ct);
        Assert.True(expiredReport.First.TimedOut);
        Assert.True(expiredReport.Second.TimedOut);
        Assert.Single(await ReadDeadlineCheckpointsAsync(expired.JobId, ct));
        Assert.Equal(1, await CountEventsAsync(member, EventCode.JobCancelled, ct));
        Assert.Equal(CheckpointStatusCode.Expired, Assert.Single(await ReadLatchesAsync(expired.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A bounded CallChild reports the timeout on its job outcome")]
    public async Task Bounded_execute_child_surfaces_the_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-call-child-bounded", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = await OnlyChildAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(child, ct));

        // One child needs no group deadline checkpoint: the latch's own expiration already is the one instant.
        Assert.Empty(await ReadDeadlineCheckpointsAsync(parent.JobId, ct));

        await RewindLatchAsync(parent.JobId, await ChildTimeoutSpec.ChildLatchNameAsync(Db, child, ct), ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));

        var report = await Jobs.GetResultAsync<ChildOutcomeEntry>(parent, ct);
        Assert.True(report.TimedOut);
        Assert.False(report.Succeeded);
        Assert.Equal(JobStatusCode.Cancelled, report.Status);
        Assert.Equal(JobStatusCode.Cancelled, (await ReadJobAsync(child, ct)).Status);
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);
    }

    [Fact(DisplayName = "A bounded Map reports the timeout while keeping its item keying")]
    public async Task Bounded_map_surfaces_the_timeout() => await AssertWrapperTimesOutAsync("job-parent-map-bounded");

    [Fact(DisplayName = "A lineage map shows the child wait a parent is parked on, with its deadline when bounded")]
    public async Task Lineage_map_shows_the_active_child_wait()
    {
        var ct = TestContext.Current.CancellationToken;
        var bounded = await StartGroupParentAsync("job-parent-join-children", ["job-wait-signal"], ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(bounded, ct));

        var latch = Assert.Single(await ReadLatchesAsync(bounded.JobId, ct));
        var boundedMap = await Jobs.GetLineageMapAsync(bounded, ct: ct);
        Assert.NotNull(boundedMap!.ActiveWait);
        Assert.Equal(CheckpointKindCode.Child, boundedMap.ActiveWait!.Kind);
        Assert.Equal(boundedMap.ActiveWait.ChildName, boundedMap.ActiveWait.Name);
        Assert.NotEqual(latch.CheckpointName, boundedMap.ActiveWait.Name);
        Assert.Equal(latch.DueAtUtc, boundedMap.ActiveWait.DueAtUtc);

        var unbounded = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(unbounded, ct));

        var unboundedMap = await Jobs.GetLineageMapAsync(unbounded, ct: ct);
        Assert.NotNull(unboundedMap!.ActiveWait);
        Assert.Equal(CheckpointKindCode.Child, unboundedMap.ActiveWait!.Kind);
        Assert.Null(unboundedMap.ActiveWait.DueAtUtc);

        // The child is named as its parent called it, by name and ref, on every read of the wait.
        var echo = Assert.Single(unboundedMap.Children);
        Assert.Equal("echo", echo.ChildName);
        Assert.Equal((echo.JobRef, "echo"), (unboundedMap.ActiveWait.ChildJobRef, unboundedMap.ActiveWait.ChildName));
        var explained = await Jobs.ExplainAsync(unbounded, ct);
        Assert.Equal((echo.JobRef, "echo"), (explained!.ActiveWait!.ChildJobRef, explained.ActiveWait.ChildName));
        Assert.Contains($"waiting for child 'echo' ({echo.JobRef})", explained.Headline, StringComparison.Ordinal);
        Assert.Equal("Child 'echo' pending.", (await ReadSingleEventAsync(unbounded.JobId, EventCode.JobSuspended, ct)).EventMessage);

        // Its landing tells the parent's timeline which child ended, and how.
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(echo.JobId, ct));
        var landing = await ReadSingleEventAsync(unbounded.JobId, EventCode.JobSignalRaised, ct);
        Assert.Equal("Child 'echo' succeeded.", landing.EventMessage);
        Assert.Equal((echo.JobRef.ToString(), "succeeded"), (EventDetail(landing, "child"), EventDetail(landing, "status")));
    }

    // Every bounded wrapper resolves the same way: one member is let through, the group deadline is
    // rewound past, and the parent resumes reporting a group timeout beside the member that landed.
    private async Task AssertWrapperTimesOutAsync(string parentJobName)
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, parentJobName, JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        var members = await ChildIdsAsync(parent.JobId, ct);
        Assert.Equal(2, members.Count);
        var fast = members.Single(kv => kv.Key.EndsWith("fast", StringComparison.Ordinal)).Value;
        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(JobLookup.ById(fast), "go", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(fast, ct));
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        await ExpireGroupWaitAsync(parent.JobId, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));

        var report = await Jobs.GetResultAsync<ChildGroupReport>(parent, ct);
        Assert.True(report.TimedOut);
        Assert.False(report.Succeeded);
        Assert.True(report.Children[0].Succeeded);
        Assert.False(report.Children[0].TimedOut);
        Assert.True(report.Children[1].TimedOut);
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(parent.JobId, ct)).Status);
        Assert.Equal(JobStatusCode.Succeeded, (await ReadJobAsync(fast, ct)).Status);
    }

    private async Task<EnqueueJobResponse> StartGroupParentAsync(string parentJobName, string[] childJobNames, CancellationToken ct) =>
        await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, parentJobName, JobPayload.Json(new ChildGroupStart(childJobNames))),
            ct
        );

    private async Task RunChildrenAsync(long parentId, RunOnceStatus expected, CancellationToken ct)
    {
        foreach (var childId in (await ChildIdsAsync(parentId, ct)).Values)
        {
            Assert.Equal(expected, await Runtime.RunOnceAsync(childId, ct));
        }
    }

    private async Task<long> OnlyChildAsync(long parentId, CancellationToken ct) =>
        Assert.Single(await Db.From<JobEntity>().Where(j => j.ParentJobId == parentId).ToListAsync(ct)).Id;

    private async Task<IReadOnlyDictionary<string, long>> ChildIdsAsync(long parentId, CancellationToken ct)
    {
        var children = await Db.From<JobEntity>().Where(j => j.ParentJobId == parentId).ToListAsync(ct);
        return children.ToDictionary(j => j.IdempotencyKey!, j => j.Id, StringComparer.Ordinal);
    }

    private async Task<IReadOnlyList<CheckpointEntity>> ReadDeadlineCheckpointsAsync(long jobId, CancellationToken ct)
    {
        var variables = await Db.From<CheckpointEntity>()
            .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Variable)
            .ToListAsync(ct);
        // The framework's own constant, not a copy: a spec that recognised the checkpoint by a stale literal
        // would stop finding it and quietly assert nothing.
        return [.. variables.Where(c => c.CheckpointName.StartsWith(JobContext.GroupDeadlinePrefix, StringComparison.Ordinal))];
    }

    private async Task<IReadOnlyList<CheckpointEntity>> ReadLatchesAsync(long jobId, CancellationToken ct) =>
        [.. (await ReadSignalsAsync(jobId, ct)).Where(c => c.Kind == CheckpointKindCode.Child)];

    // A member's latch is armed with the group's stored instant itself, so its due is that instant to the
    // millisecond every provider stores, however long the walk took to reach it.
    private static void AssertDueAtGroupDeadline(CheckpointEntity latch, DateTime deadlineAtUtc)
    {
        Assert.NotNull(latch.DueAtUtc);
        Assert.True(
            (latch.DueAtUtc!.Value - deadlineAtUtc).Duration() <= TimeSpan.FromMilliseconds(1),
            $"{latch.CheckpointName} due {latch.DueAtUtc:O} is not the group deadline {deadlineAtUtc:O}."
        );
    }

    // The stored deadline is UTC ticks, so the assertion reads exactly the bytes the handler wrote.
    private static DateTime DeadlineOf(CheckpointEntity checkpoint) =>
        new(long.Parse(Encoding.UTF8.GetString(checkpoint.Value!), CultureInfo.InvariantCulture), DateTimeKind.Utc);

    // The same staging the public ForceGroupWaitTimeoutDueAsync helper performs, called through the one
    // implementation both share: this spec drives a WorkerRuntime rather than an IActaTestHost, so it
    // reaches the code rather than the facade. TestHostHelpersSpec covers the public helper itself.
    private Task ExpireGroupWaitAsync(long parentId, CancellationToken ct) => ExpireGroupWaitAsync(parentId, checkpointName: null, ct);

    // A named checkpoint expires one group on a job holding several. The public helper takes no name on
    // purpose (an author cannot know a derived checkpoint name), so this is the seam a spec uses to prove the
    // groups are independent rather than the helper's whole-job reach.
    private async Task ExpireGroupWaitAsync(long parentId, string? checkpointName, CancellationToken ct)
    {
        var past = DateTime.UtcNow.AddMinutes(-1);
        Assert.NotEqual(0, await WaitTimeoutStaging.ForceGroupWaitDueAsync(Db, parentId, past, ct, checkpointName));
        await RewindRuntimeAsync(parentId, past, ct);
    }

    // Spends part of the group's budget without waiting for real time, by moving the stored deadline
    // alone. Deliberately not the shared expiry staging: an armed latch keeps its own due while the
    // remaining time shrinks under it, and that is the property two of these facts assert.
    private async Task SetGroupDeadlineAsync(long parentId, DateTime deadlineAtUtc, CancellationToken ct)
    {
        foreach (var checkpoint in await ReadDeadlineCheckpointsAsync(parentId, ct))
        {
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.checkpoints SET value = @p_value"
                    + " WHERE job_id = @p_id AND checkpoint_kind_code = 10 /* CheckpointKindCode.Variable */ AND checkpoint_name = @p_name",
                ct,
                ("@p_value", Encoding.UTF8.GetBytes(deadlineAtUtc.Ticks.ToString(CultureInfo.InvariantCulture))),
                ("@p_id", parentId),
                ("@p_name", checkpoint.CheckpointName)
            );
        }
    }

    private async Task RewindLatchAsync(long parentId, string latchName, CancellationToken ct)
    {
        var past = DateTime.UtcNow.AddMinutes(-1);
        await Db.ExecuteRawAsync(
            "UPDATE {schema}.checkpoints SET due_at_utc = @p_due"
                + " WHERE job_id = @p_id AND checkpoint_kind_code = 50 /* CheckpointKindCode.Child */ AND checkpoint_name = @p_name",
            ct,
            ("@p_due", past),
            ("@p_id", parentId),
            ("@p_name", latchName)
        );
        await RewindRuntimeAsync(parentId, past, ct);
    }

    private Task RewindRuntimeAsync(long jobId, DateTime past, CancellationToken ct) =>
        Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET next_run_at_utc = @p_next WHERE job_id = @p_id",
            ct,
            ("@p_next", past),
            ("@p_id", jobId)
        );

    private Task SetJobStatusReadyAsync(long jobId, CancellationToken ct) =>
        Db.ExecuteRawAsync(
            "UPDATE {schema}.jobs_state SET job_status_code = @p_status, next_run_at_utc = @p_now WHERE job_id = @p_id",
            ct,
            ("@p_status", (byte)JobStatusCode.Ready),
            ("@p_now", DateTime.UtcNow.AddMinutes(-1)),
            ("@p_id", jobId)
        );

    // Releases the member behind a `sys.child.{ref}` latch by raising the signal its handler parks on.
    private async Task CompleteHeldChildAsync(string latchName, CancellationToken ct)
    {
        var child = JobLookup.ByRef(new JobRef(Guid.ParseExact(latchName[RaiseChildLatch.NamePrefix.Length..], "N")));
        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(child, "go", JobPayload.None, ct: ct)).Action);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync((await Jobs.GetIdAsync(child, ct))!.JobId, ct));
    }
}
