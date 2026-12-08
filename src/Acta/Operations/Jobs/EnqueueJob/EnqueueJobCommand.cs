using System.Data.Common;

namespace Acta;

/// <summary>
/// One job to enqueue, through the caller's <c>Transaction</c> when it is set, and only while <c>ParentFence</c> holds
/// the parent when a running handler starts it as a child. <c>JobRef</c> is the ref to give the job; null mints one.
/// <c>Batch</c> is the batch operation that may write the job together with others enqueued at the same moment; null
/// writes it alone.
/// </summary>
internal sealed class EnqueueJobCommand
{
    public readonly EnqueueJobRequest Request;
    public readonly DbTransaction? Transaction;
    public readonly ExecutionFence? ParentFence;
    public readonly Guid? JobRef;
    public readonly EnqueueJobsHandler? Batch;

    public EnqueueJobCommand(
        EnqueueJobRequest Request,
        DbTransaction? Transaction = null,
        ExecutionFence? ParentFence = null,
        Guid? JobRef = null,
        EnqueueJobsHandler? Batch = null
    )
    {
        this.Request = Request;
        this.Transaction = Transaction;
        this.ParentFence = ParentFence;
        this.JobRef = JobRef;
        this.Batch = Batch;
    }
}
