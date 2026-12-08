namespace Acta.AspNetCore;

/// <summary>Body of a batch enqueue: an ordered list of jobs to insert atomically, at most 1,000 per request.</summary>
internal sealed class EnqueueJobsRequest
{
    /// <summary>The jobs to enqueue, in order; at least one and at most 1,000.</summary>
    public IReadOnlyList<EnqueueJobRequest>? Jobs { get; init; }

    public EnqueueJobsRequest(IReadOnlyList<EnqueueJobRequest>? Jobs = null)
    {
        this.Jobs = Jobs;
    }
}
