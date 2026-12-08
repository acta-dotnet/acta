namespace Acta;

/// <summary>
/// What a batched enqueue answers: one <see cref="EnqueueJobResponse"/> per request, positionally aligned, so
/// <c>Jobs[i]</c> answers <c>requests[i]</c>.
/// </summary>
public sealed class EnqueueJobsResponse
{
    /// <summary>One enqueue outcome per request in the batch, in the order sent.</summary>
    public IReadOnlyList<EnqueueJobResponse> Jobs { get; init; }

    public EnqueueJobsResponse(IReadOnlyList<EnqueueJobResponse> Jobs)
    {
        this.Jobs = Jobs;
    }
}
