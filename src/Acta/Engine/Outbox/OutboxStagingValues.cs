namespace Acta;

/// <summary>
/// The canonical, caller-supplied columns of one staged external-outbox row, projected from a validated
/// <see cref="EnqueueJobRequest"/> by <see cref="OutboxStaging"/>. Carries only what the producer
/// writes: <c>job_ref</c> is the ref of the job the record becomes, minted here, and the operational columns
/// (<c>created_at_utc</c>, <c>outbox_status_code</c>, <c>failure_count</c>, <c>next_attempt_at_utc</c>, the claim
/// pair, <c>failure_message</c>) are omitted so the database defaults apply. Each provider staging extension
/// binds these fields into its own canonical INSERT.
/// </summary>
internal readonly struct OutboxStagingValues
{
    public Guid JobRef { get; init; }
    public string JobNamespace { get; init; }
    public string JobName { get; init; }
    public byte InputFormatId { get; init; }
    public byte[]? Input { get; init; }
    public string? IdempotencyKey { get; init; }
    public string? CorrelationKey { get; init; }
    public string? ConcurrencyKey { get; init; }
    public string? Lane { get; init; }
    public byte? PriorityCode { get; init; }
    public DateTime? NextRunAtUtc { get; init; }
    public int? DelaySeconds { get; init; }
    public string? TenantName { get; init; }
    public string? Meta { get; init; }

    public OutboxStagingValues(
        Guid JobRef,
        string JobNamespace,
        string JobName,
        byte InputFormatId,
        byte[]? Input,
        string? IdempotencyKey,
        string? CorrelationKey,
        string? ConcurrencyKey,
        string? Lane,
        byte? PriorityCode,
        DateTime? NextRunAtUtc,
        int? DelaySeconds,
        string? TenantName,
        string? Meta
    )
    {
        this.JobRef = JobRef;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.InputFormatId = InputFormatId;
        this.Input = Input;
        this.IdempotencyKey = IdempotencyKey;
        this.CorrelationKey = CorrelationKey;
        this.ConcurrencyKey = ConcurrencyKey;
        this.Lane = Lane;
        this.PriorityCode = PriorityCode;
        this.NextRunAtUtc = NextRunAtUtc;
        this.DelaySeconds = DelaySeconds;
        this.TenantName = TenantName;
        this.Meta = Meta;
    }
}
