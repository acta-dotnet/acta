namespace Acta.EntityFrameworkCore;

/// <summary>A job staged on a context by <c>db.Enqueue(...)</c>, for the context's next <c>SaveChangesAsync</c> to write.</summary>
public sealed class StagedJob
{
    internal StagedJob() { }

    /// <summary>
    /// The enqueue's answer, null until a save has written the job, and always under <c>UseActaOutbox</c>, whose save
    /// enqueues nothing. A save the execution strategy retried answers for its last attempt that committed. Inside a transaction the
    /// application opened on the context, the job and this answer are provisional until that transaction commits and name
    /// nothing after a rollback.
    /// </summary>
    public EnqueueJobResponse? Receipt { get; internal set; }

    /// <summary>
    /// The job's ref, null until a save has written the job: the receipt's under <c>UseActa</c>, and under
    /// <c>UseActaOutbox</c> the bare ref of the job the relay enqueues for the row, which names no job until the relay has
    /// carried it, and none when the row's idempotency key is another job's. Provisional, like <see cref="Receipt"/>,
    /// inside a transaction the application opened.
    /// </summary>
    public JobRef? Ref { get; internal set; }
}
