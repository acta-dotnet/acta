namespace Acta;

/// <summary>One held execution of a worker, and the lease window to push it to.</summary>
internal sealed class ExtendJobLeaseCommand
{
    public readonly int WorkerId;
    public readonly int LeaseTtlSeconds;
    public readonly long JobId;
    public readonly long ExecutionNumber;

    public ExtendJobLeaseCommand(int WorkerId, int LeaseTtlSeconds, long JobId, long ExecutionNumber)
    {
        this.WorkerId = WorkerId;
        this.LeaseTtlSeconds = LeaseTtlSeconds;
        this.JobId = JobId;
        this.ExecutionNumber = ExecutionNumber;
    }
}
