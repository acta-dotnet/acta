namespace Acta;

/// <summary>
/// One reclaim pass's outcome: how many leases were reclaimed, which children landed terminal Failed
/// (budget exhausted) by their refs with their parent ids, so the caller can raise each child-done latch, and how many
/// stranded lanes had their lowest Blocked member released.
/// </summary>
internal sealed record ReclaimStuckJobsResponse(
    int Reclaimed,
    IReadOnlyList<(Guid ChildJobRef, long ParentJobId)> FailedChildren,
    int RepairedLanes
);
