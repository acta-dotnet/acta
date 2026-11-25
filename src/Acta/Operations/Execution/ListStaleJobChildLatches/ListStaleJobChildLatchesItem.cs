namespace Acta;

/// <summary>
/// One stale child-done latch: a live parent's Pending <c>sys.child.{ref}</c> checkpoint whose child is already
/// terminal (its raise was lost to a crash, or the latch was re-armed after a state reset) or whose
/// child row no longer exists. <see cref="ChildStatus"/> is null when the row is gone.
/// </summary>
[DbProjection(ByName = true)]
internal sealed record ListStaleJobChildLatchesItem(long ParentJobId, Guid ChildJobRef, JobStatusCode? ChildStatus);
