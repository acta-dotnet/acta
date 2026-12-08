namespace Acta;

/// <summary>
/// One heartbeat of a worker: the executions and lock holds this process holds, the lease window to push them to,
/// whether it is draining, and the recovery interval when this worker takes its namespace's recovery pass (null when it
/// runs no recovery).
/// </summary>
internal sealed class ExtendWorkerLeasesCommand
{
    public readonly int WorkerId;
    public readonly int LeaseTtlSeconds;
    public readonly bool Draining;
    public readonly IReadOnlyList<(long JobId, long ExecutionNumber)> Executions;
    public readonly IReadOnlyList<LockToken> Locks;
    public readonly int? RecoveryIntervalSeconds;

    public ExtendWorkerLeasesCommand(
        int WorkerId,
        int LeaseTtlSeconds,
        bool Draining,
        IReadOnlyList<(long JobId, long ExecutionNumber)> Executions,
        IReadOnlyList<LockToken> Locks,
        int? RecoveryIntervalSeconds = null
    )
    {
        this.WorkerId = WorkerId;
        this.LeaseTtlSeconds = LeaseTtlSeconds;
        this.Draining = Draining;
        this.Executions = Executions;
        this.Locks = Locks;
        this.RecoveryIntervalSeconds = RecoveryIntervalSeconds;
    }
}
