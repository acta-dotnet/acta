namespace Acta;

/// <summary>A requeue of a source's quarantined rows to park; null <c>JobRefs</c> targets every one.</summary>
internal sealed record RequeueOutboxCommand(string JobNamespace, IReadOnlyList<JobRef>? JobRefs, string? ReasonMessage, string? Actor);
