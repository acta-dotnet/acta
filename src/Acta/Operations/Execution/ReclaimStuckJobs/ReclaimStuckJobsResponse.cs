namespace Acta;

/// <summary>
/// One reclaim call's outcome: how many leases were reclaimed, which children landed terminal Failed
/// (budget exhausted) by their refs with their parent ids, so the caller can raise each child-done latch, how many
/// stranded lanes had their lowest Blocked member released, and the row the next call reads on past, null once the
/// walk reached the last stuck job.
/// </summary>
internal sealed class ReclaimStuckJobsResponse
{
    public readonly int Reclaimed;
    public readonly IReadOnlyList<(Guid ChildJobRef, long ParentJobId)> FailedChildren;
    public readonly int RepairedLanes;
    public readonly ReclaimCursor? Next;

    public ReclaimStuckJobsResponse(
        int Reclaimed,
        IReadOnlyList<(Guid ChildJobRef, long ParentJobId)> FailedChildren,
        int RepairedLanes,
        ReclaimCursor? Next
    )
    {
        this.Reclaimed = Reclaimed;
        this.FailedChildren = FailedChildren;
        this.RepairedLanes = RepairedLanes;
        this.Next = Next;
    }
}
