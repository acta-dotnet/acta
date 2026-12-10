using Xunit;

namespace Acta.Tests.Jobs;

/// <summary>
/// The lineage map's active-wait projection. It shares the explainer's precedence (signal, then child
/// latch, then timer) and carries each wait's stored expiration, so a map shows what a parent is
/// parked on and when it gives up. A capped set keeps the rows nearest the focus.
/// </summary>
public class JobLineageMapperTests
{
    private static readonly DateTime Now = new(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_map_keeps_the_newest_steps_and_nearest_ancestors_and_flags_the_rest()
    {
        // As the read hands them over: steps newest first, ancestors farthest first, one past each limit.
        var steps = Enumerable
            .Range(0, GetJobLineageMapHandler.StepLimit + 1)
            .Select(i => new GetJobLineageMapStepRow($"step-{GetJobLineageMapHandler.StepLimit - i:D3}", StepStatusCode.Succeeded))
            .ToList();
        var ancestors = Enumerable.Range(0, GetJobLineageMapHandler.AncestorLimit + 1).Select(_ => Focus()).ToList();

        var map = GetJobLineageMapHandler.Map(new GetJobLineageMapRows(Focus(), ancestors, steps, [], []), childLimit: 10);

        Assert.True(map.StepsHasMore);
        Assert.Equal(GetJobLineageMapHandler.StepLimit, map.Steps.Count);
        Assert.Equal("step-001", map.Steps[0].Name);
        Assert.Equal($"step-{GetJobLineageMapHandler.StepLimit:D3}", map.Steps[^1].Name);
        Assert.True(map.AncestorsHasMore);
        Assert.Equal(GetJobLineageMapHandler.AncestorLimit, map.Ancestors.Count);
        Assert.Same(ancestors[1], map.Ancestors[0]);
        Assert.Same(ancestors[^1], map.Ancestors[^1]);
        Assert.False(GetJobLineageMapHandler.Map(new GetJobLineageMapRows(Focus(), [], steps[1..], [], []), 10).StepsHasMore);
        Assert.False(GetJobLineageMapHandler.Map(new GetJobLineageMapRows(Focus(), ancestors[1..], [], [], []), 10).AncestorsHasMore);
    }

    [Fact]
    public void A_bounded_child_wait_is_the_active_wait_and_carries_its_deadline()
    {
        var map = Map(Checkpoint(CheckpointKindCode.Child, "sys.child.019826f0000070008000000000000042", Now.AddMinutes(30)));

        Assert.NotNull(map.ActiveWait);
        Assert.Equal(CheckpointKindCode.Child, map.ActiveWait!.Kind);
        Assert.Equal("sys.child.019826f0000070008000000000000042", map.ActiveWait.Name);
        Assert.Equal(Now.AddMinutes(30), map.ActiveWait.DueAtUtc);
    }

    [Fact]
    public void A_child_wait_reads_by_the_name_its_parent_gave_the_child()
    {
        var named = new GetJobLineageMapCheckpointRow(
            CheckpointKindCode.Child,
            "sys.child.019826f0000070008000000000000042",
            CheckpointStatusCode.Pending,
            null,
            ChildName: "refund"
        );

        Assert.Equal("refund", Map(named).ActiveWait!.Name);
    }

    [Fact]
    public void An_unbounded_child_wait_is_the_active_wait_with_no_deadline()
    {
        var map = Map(Checkpoint(CheckpointKindCode.Child, "sys.child.019826f0000070008000000000000042", due: null));

        Assert.NotNull(map.ActiveWait);
        Assert.Equal(CheckpointKindCode.Child, map.ActiveWait!.Kind);
        Assert.Null(map.ActiveWait.DueAtUtc);
    }

    [Fact]
    public void A_bounded_signal_wait_carries_its_deadline_and_still_outranks_a_child_latch()
    {
        var map = Map(
            Checkpoint(CheckpointKindCode.Child, "sys.child.019826f0000070008000000000000042", Now.AddMinutes(5)),
            Checkpoint(CheckpointKindCode.Signal, "approval", Now.AddMinutes(30))
        );

        Assert.Equal(CheckpointKindCode.Signal, map.ActiveWait!.Kind);
        Assert.Equal(Now.AddMinutes(30), map.ActiveWait.DueAtUtc);
    }

    [Fact]
    public void A_pending_timer_is_the_active_wait_until_it_fires_and_a_child_latch_outranks_it()
    {
        var timer = Checkpoint(CheckpointKindCode.Timer, "nap", Now.AddMinutes(30));
        var fired = new GetJobLineageMapCheckpointRow(CheckpointKindCode.Timer, "nap", CheckpointStatusCode.Set, Now);

        var wait = Map(timer).ActiveWait;

        Assert.Equal((CheckpointKindCode.Timer, "nap", Now.AddMinutes(30)), (wait!.Kind, wait.Name, wait.DueAtUtc));
        Assert.Null(Map(fired).ActiveWait);
        Assert.Null(Map(Checkpoint(CheckpointKindCode.Variable, "charge", due: null)).ActiveWait);
        Assert.Equal(
            CheckpointKindCode.Child,
            Map(timer, Checkpoint(CheckpointKindCode.Child, "sys.child.019826f0000070008000000000000042", due: null)).ActiveWait!.Kind
        );
    }

    [Fact]
    public void A_set_child_latch_is_not_an_active_wait()
    {
        var map = Map(
            new GetJobLineageMapCheckpointRow(
                CheckpointKindCode.Child,
                "sys.child.019826f0000070008000000000000042",
                CheckpointStatusCode.Set,
                null
            )
        );

        Assert.Null(map.ActiveWait);
    }

    private static GetJobLineageMapCheckpointRow Checkpoint(CheckpointKindCode kind, string name, DateTime? due) =>
        new(kind, name, CheckpointStatusCode.Pending, due);

    private static GetJobLineageMapResponse Map(params GetJobLineageMapCheckpointRow[] checkpoints) =>
        GetJobLineageMapHandler.Map(new GetJobLineageMapRows(Focus(), [], [], checkpoints, []), childLimit: 10);

    private static GetJobLineageMapNode Focus() =>
        new(
            JobId: 4821,
            JobRef: new JobRef(Guid.NewGuid()),
            JobNamespace: "payments",
            JobName: "checkout",
            Status: JobStatusCode.Suspended,
            ParentJobId: null,
            ParentJobRef: null,
            LineageRootJobId: null,
            LineageRootJobRef: null,
            CreatedAtUtc: Now,
            ModifiedAtUtc: Now
        );
}
