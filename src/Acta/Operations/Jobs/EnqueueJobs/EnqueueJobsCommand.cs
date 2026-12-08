using System.Data.Common;

namespace Acta;

/// <summary>
/// The jobs to enqueue in one statement, through the caller's <c>Transaction</c> when it is set. <c>JobRefs</c> gives each
/// job its ref by position; null mints them. <c>ParentFence</c> is set when a parent's running handler starts a batch of
/// children, so the batch lands only while that attempt still holds the parent.
/// </summary>
internal sealed class EnqueueJobsCommand
{
    public readonly IReadOnlyList<EnqueueJobRequest> Requests;
    public readonly DbTransaction? Transaction;
    public readonly IReadOnlyList<Guid>? JobRefs;
    public readonly ExecutionFence? ParentFence;

    public EnqueueJobsCommand(
        IReadOnlyList<EnqueueJobRequest> Requests,
        DbTransaction? Transaction = null,
        IReadOnlyList<Guid>? JobRefs = null,
        ExecutionFence? ParentFence = null
    )
    {
        this.Requests = Requests;
        this.Transaction = Transaction;
        this.JobRefs = JobRefs;
        this.ParentFence = ParentFence;
    }
}
