namespace Acta;

/// <summary>
/// Common per-enqueue choices for the typed and call <c>EnqueueAsync</c> facades, the alternative to constructing a wire
/// <see cref="EnqueueJobRequest"/>. Every member is optional; the job name, namespace, and payload format come from the
/// generated manifest, through the input type's descriptor or the call.
/// </summary>
public sealed class JobEnqueueOptions
{
    /// <summary>
    /// Namespace to enqueue into, in place of the one a generated call or a bare input's job goes to, the container's
    /// <c>OverrideNamespace</c> included. A bare input whose type has a job in more than one namespace needs it: when
    /// <c>null</c> such an input is refused as ambiguous. A caller with no manifest to override names the namespace here.
    /// </summary>
    public string? JobNamespace { get; init; }

    /// <summary>
    /// Exact final idempotency key, unique per namespace for root jobs and compared with its case. A second
    /// enqueue with the same key returns the existing Job (<see cref="EnqueueJobAction.Deduplicated"/>).
    /// Mutually exclusive with <see cref="JobEnqueueOptionsBuilder.IdempotencyKeyFor"/>.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Business key scoped automatically to the resolved job definition (<c>&lt;jobName&gt;:&lt;businessKey&gt;</c>)
    /// via <see cref="Acta.IdempotencyKey.ForDefinition"/>. Mutually exclusive with <see cref="IdempotencyKey"/>.
    /// </summary>
    internal string? IdempotencyBusinessKey { get; init; }

    /// <summary>
    /// Correlation id for cross-system tracing: a W3C trace id or a caller's own custom value, at most
    /// 128 chars. <c>null</c> = uncorrelated.
    /// </summary>
    public string? CorrelationKey { get; init; }

    /// <summary>
    /// Named admission key: at most the definition's <c>ConcurrencyLimit</c> Jobs per (namespace, key) are in flight
    /// at a time, one when no limit is declared (admission only, no per-key ordering).
    /// </summary>
    public string? ConcurrencyKey { get; init; }

    /// <summary>
    /// Lane id: the Jobs of one lane in one namespace run one at a time, in enqueue order, while different lanes run
    /// in parallel, the equivalent of an SQS FIFO message group. A laned Job waits as
    /// <see cref="JobStatus.Blocked"/> until every older Job of its lane has finished, so a retrying, delayed,
    /// suspended, or paused Job holds the lane until it settles, and priority never reorders one. A lane is a name,
    /// folded to lowercase. Overrides the definition's <see cref="JobAttribute.Lane"/> but cannot clear it; a child never
    /// inherits a lane, and one whose lane equals an unfinished ancestor's is rejected (<see cref="EnqueueRejectionReason.AncestorLane"/>).
    /// </summary>
    public string? Lane { get; init; }

    /// <summary>
    /// Claim-order priority override. <c>null</c> = the definition's declared priority.
    /// </summary>
    public JobPriority? Priority { get; init; }

    /// <summary>
    /// Tags attached at enqueue (name + optional value); names must be unique within the request.
    /// </summary>
    public IReadOnlyList<TagInput>? Tags { get; init; }

    /// <summary>
    /// Absolute caller-supplied claim instant (delayed enqueue). <c>null</c> = no absolute time.
    /// Treated as UTC. Mutually exclusive with <see cref="DelaySeconds"/>; for a relative delay prefer
    /// <see cref="DelaySeconds"/> so the frontend clock does not affect scheduling.
    /// </summary>
    public DateTime? NextRunAtUtc { get; init; }

    /// <summary>
    /// Relative delayed-enqueue resolved on the database clock (<c>db_now + DelaySeconds</c>) at
    /// insert. <c>null</c> = no relative delay. Mutually exclusive with <see cref="NextRunAtUtc"/>.
    /// </summary>
    public int? DelaySeconds { get; init; }

    /// <summary>
    /// Enqueue as a child of this Job. The parent must exist and be non-terminal; the row inherits
    /// the parent's lineage root and, when <see cref="CorrelationKey"/> is unset, its correlation id.
    /// <see cref="IdempotencyKey"/> dedup is scoped to the direct parent (sibling-unique) instead of the
    /// namespace. <c>null</c> = root job.
    /// </summary>
    public long? ParentJobId { get; init; }

    /// <summary>
    /// Registered tenant this Job is <em>about</em> (the customer / business entity), resolved to a tenant
    /// id at insert. A name, folded to lowercase (a customer code in dotted kebab); an unknown or inactive
    /// tenant rejects the enqueue. <c>null</c> = no tenant for a root Job; a child Job with <c>null</c> here
    /// inherits its parent's tenant.
    /// </summary>
    public string? TenantName { get; init; }

    /// <summary>
    /// Explicit opt-in for a child <see cref="TenantName"/> that differs from the parent's tenant.
    /// Without it a cross-tenant child enqueue is rejected, so an accidental mismatch cannot split a
    /// workflow's lineage across tenants silently.
    /// </summary>
    public bool OverrideParentTenant { get; init; }
}
