namespace Acta;

/// <summary>
/// The namespace whose lapsed leases to reclaim, the row the batch reads on past (the default from the start), and the
/// workers a starting host released because their process had ended: SQLite records their jobs as released, not as a
/// lease that ran out.
/// </summary>
internal sealed class ReclaimStuckJobsCommand
{
    public readonly int NamespaceId;
    public readonly IReadOnlyList<int>? ReleasedWorkerIds;
    public readonly ReclaimCursor After;

    public ReclaimStuckJobsCommand(int NamespaceId, IReadOnlyList<int>? ReleasedWorkerIds, ReclaimCursor After)
    {
        this.NamespaceId = NamespaceId;
        this.ReleasedWorkerIds = ReleasedWorkerIds;
        this.After = After;
    }

    /// <summary>
    /// The most stuck jobs one call reads, so a call is a short transaction however many leases a crash left expired.
    /// A call that read this many answers the last row it read, and the recovery pass calls again from there: a job
    /// another transaction holds is left for the next pass and never holds up the ones behind it.
    /// </summary>
    public const int BatchSize = 100;
}
