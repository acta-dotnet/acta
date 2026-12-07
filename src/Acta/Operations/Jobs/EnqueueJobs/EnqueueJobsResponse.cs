namespace Acta;

/// <summary>
/// What a batched enqueue answers: one <see cref="EnqueueJobResponse"/> per request, positionally aligned, so
/// <c>Jobs[i]</c> answers <c>requests[i]</c>.
/// </summary>
/// <param name="Jobs">One enqueue outcome per request in the batch, in the order sent.</param>
public sealed record EnqueueJobsResponse(IReadOnlyList<EnqueueJobResponse> Jobs);
