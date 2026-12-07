namespace Acta.AspNetCore;

/// <summary>Body of a batch enqueue: an ordered list of jobs to insert atomically, at most 1,000 per request.</summary>
/// <param name="Jobs">The jobs to enqueue, in order; at least one and at most 1,000.</param>
internal sealed record EnqueueJobsRequest(IReadOnlyList<EnqueueJobRequest>? Jobs = null);
