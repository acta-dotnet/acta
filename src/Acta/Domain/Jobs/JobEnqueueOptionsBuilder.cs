namespace Acta;

/// <summary>
/// Fluent builder for <see cref="JobEnqueueOptions"/>: the <c>configure</c> callback of the typed and call
/// <c>EnqueueAsync</c>, <c>ScheduleAsync</c>, and the child-start verbs. Validation is eager at each setter; tag
/// dedupe is last-write-wins; <see cref="Build"/> snapshots repeatably.
/// </summary>
public sealed class JobEnqueueOptionsBuilder
{
    private string? _namespace;
    private string? _idempotencyKey;
    private string? _idempotencyBusinessKey;
    private string? _correlationKey;
    private string? _concurrencyKey;
    private string? _lane;
    private JobPriority? _priority;
    private DateTime? _nextRunAtUtc;
    private int? _delaySeconds;
    private long? _parentId;
    private string? _tenantName;
    private bool _overrideParentTenant;
    private readonly Dictionary<string, TagInput> _tags = new(StringComparer.Ordinal);

    /// <summary>
    /// Namespace to enqueue into, in place of the one the call or the bare input goes to, an override included. A bare
    /// input whose type has a job in more than one namespace needs it, and so does a call written in a contracts
    /// assembly when the worker's container overrides its namespace.
    /// </summary>
    public JobEnqueueOptionsBuilder JobNamespace(string jobNamespace)
    {
        jobNamespace = NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace), reserveSystem: true);
        _namespace = jobNamespace;
        return this;
    }

    /// <summary>
    /// Set an already resolved final idempotency key. The key keeps its case and may not start with <c>sys.</c>.
    /// Last-call-wins with <see cref="IdempotencyKeyFor"/>, which it clears.
    /// </summary>
    public JobEnqueueOptionsBuilder IdempotencyKey(string idempotencyKey)
    {
        idempotencyKey = Acta.IdempotencyKey.Canonicalize(idempotencyKey, nameof(idempotencyKey));
        _idempotencyKey = idempotencyKey;
        _idempotencyBusinessKey = null;
        return this;
    }

    /// <summary>
    /// Set a definition-scoped idempotency key from <paramref name="businessKey"/>, composed as
    /// <c>&lt;jobName&gt;:&lt;businessKey&gt;</c> once the job route is resolved. The business key keeps its case.
    /// Last-call-wins with <see cref="IdempotencyKey"/>, which it clears.
    /// </summary>
    public JobEnqueueOptionsBuilder IdempotencyKeyFor(string businessKey)
    {
        businessKey = KeySyntax.Canonicalize(businessKey, nameof(businessKey));
        _idempotencyBusinessKey = businessKey;
        _idempotencyKey = null;
        return this;
    }

    /// <summary>
    /// Correlation id for cross-system tracing: a W3C trace id or a caller's own custom value, a key of
    /// at most 64 chars.
    /// </summary>
    public JobEnqueueOptionsBuilder CorrelationKey(string correlationKey)
    {
        _correlationKey = KeySyntax.Canonicalize(correlationKey, nameof(correlationKey), NameSyntax.DefaultMaxLength);
        return this;
    }

    /// <summary>
    /// Named admission key: at most the definition's <c>ConcurrencyLimit</c> Jobs per (namespace, key)
    /// are in flight at a time, one when no limit is declared. Trimmed; the case is kept.
    /// </summary>
    public JobEnqueueOptionsBuilder ConcurrencyKey(string concurrencyKey)
    {
        concurrencyKey = KeySyntax.Canonicalize(concurrencyKey, nameof(concurrencyKey));
        _concurrencyKey = concurrencyKey;
        return this;
    }

    /// <summary>
    /// Place the Job in a lane: the lane's Jobs in this namespace run one at a time, in enqueue order,
    /// and different lanes run in parallel. A lane is a name, folded to lowercase. See
    /// <see cref="JobEnqueueOptions.Lane"/>.
    /// </summary>
    public JobEnqueueOptionsBuilder Lane(string lane)
    {
        _lane = NameSyntax.CanonicalizeDataName(lane, nameof(lane), NameSyntax.ExtendedMaxLength, reserveSystem: true);
        return this;
    }

    /// <summary>
    /// Claim-order priority override for this row only.
    /// </summary>
    public JobEnqueueOptionsBuilder Priority(JobPriority priority)
    {
        _priority = priority;
        return this;
    }

    /// <summary>
    /// Hold the earliest claim until the absolute instant <paramref name="utc"/> (delayed enqueue),
    /// the explicit fixed-wall-clock-time path. Normalized to UTC. Last-call-wins with
    /// <see cref="Delayed"/>, which it clears.
    /// </summary>
    public JobEnqueueOptionsBuilder NextRunAt(DateTimeOffset utc)
    {
        _nextRunAtUtc = utc.UtcDateTime;
        _delaySeconds = null;
        return this;
    }

    /// <summary>
    /// Delay the earliest claim by <paramref name="delay"/>, resolved against the database clock
    /// (<c>db_now + delay</c>) at enqueue so the caller's clock never affects scheduling. Must be
    /// non-negative; rounded up to whole seconds. Last-call-wins with <see cref="NextRunAt"/>,
    /// which it clears.
    /// </summary>
    public JobEnqueueOptionsBuilder Delayed(TimeSpan delay)
    {
        _delaySeconds = DurationSyntax.ToWholeSeconds(delay, nameof(delay));
        _nextRunAtUtc = null;
        return this;
    }

    /// <summary>
    /// Enqueue as a child of the given Job. The parent must exist and be non-terminal; idempotency-key
    /// dedup becomes sibling-unique per parent.
    /// </summary>
    public JobEnqueueOptionsBuilder ParentJobId(long parentJobId)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parentJobId);
        _parentId = parentJobId;
        return this;
    }

    /// <summary>
    /// Scope this Job to a registered tenant (the customer / business entity it is about). The tenant is
    /// a name, folded to lowercase, and is resolved to a tenant id at insert; an unknown or inactive
    /// tenant rejects the enqueue. On a child enqueue a tenant that differs from the parent's is
    /// rejected unless <paramref name="overrideParent"/> explicitly opts into the cross-tenant lineage.
    /// </summary>
    public JobEnqueueOptionsBuilder TenantName(string tenantName, bool overrideParent = false)
    {
        tenantName = NameSyntax.CanonicalizeDataName(tenantName, nameof(tenantName), NameSyntax.ExtendedMaxLength, reserveSystem: true);
        _tenantName = tenantName;
        _overrideParentTenant = overrideParent;
        return this;
    }

    /// <summary>
    /// Add or replace a single tag (dotted-kebab name, optional value). Same-name calls follow
    /// last-write-wins.
    /// </summary>
    public JobEnqueueOptionsBuilder Tag(string name, string? value = null)
    {
        name = NameSyntax.CanonicalizeDataName(name, nameof(name), NameSyntax.ExtendedMaxLength, reserveSystem: true);
        if (value is { } tagValue)
        {
            TextLimits.ValidateDisplayValue(tagValue, nameof(value), NameSyntax.ExtendedMaxLength);
        }
        _tags[name] = new TagInput(name, value);
        return this;
    }

    /// <summary>
    /// Attach the conventional <c>batch</c> tag with an optional <paramref name="batchId"/> value for grouping
    /// related jobs in queries and dashboards. Equivalent to <c>Tag("batch", batchId)</c>.
    /// </summary>
    public JobEnqueueOptionsBuilder Batch(string? batchId = null) => Tag("batch", batchId);

    /// <summary>
    /// Snapshot the current builder state into a fresh <see cref="JobEnqueueOptions"/>. Safe to call
    /// repeatedly; subsequent mutation does not affect prior results.
    /// </summary>
    public JobEnqueueOptions Build() =>
        new()
        {
            JobNamespace = _namespace,
            IdempotencyKey = _idempotencyKey,
            IdempotencyBusinessKey = _idempotencyBusinessKey,
            CorrelationKey = _correlationKey,
            ConcurrencyKey = _concurrencyKey,
            Lane = _lane,
            Priority = _priority,
            Tags = _tags.Count == 0 ? null : [.. _tags.Values],
            NextRunAtUtc = _nextRunAtUtc,
            DelaySeconds = _delaySeconds,
            ParentJobId = _parentId,
            TenantName = _tenantName,
            OverrideParentTenant = _overrideParentTenant,
        };
}
