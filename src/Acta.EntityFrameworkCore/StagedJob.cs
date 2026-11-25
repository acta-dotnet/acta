namespace Acta.EntityFrameworkCore;

/// <summary>A job staged on a context by <c>db.Enqueue(...)</c>, for the context's next <c>SaveChangesAsync</c> to write.</summary>
public sealed class StagedJob
{
    internal StagedJob() { }

    /// <summary>
    /// The enqueue's answer, null until a save has written the job. A save the execution strategy retried answers for its
    /// last attempt. Inside a transaction the application opened on the context, the job and this answer are provisional
    /// until that transaction commits and name nothing after a rollback.
    /// </summary>
    public EnqueueJobResponse? Receipt { get; internal set; }
}
