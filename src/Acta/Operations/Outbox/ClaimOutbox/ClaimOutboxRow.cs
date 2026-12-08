namespace Acta;

/// <summary>
/// One claimed external-outbox row: the positional projection of a source row and the fields the relay needs to
/// reconstruct an <see cref="EnqueueJobRequest"/> and finalize under the current claim token. The constructor order is
/// the <c>[DbProjection]</c> contract and must match the SELECT column order in every dialect's <c>ClaimOutbox</c> SQL
/// at every position. Binary is read as <c>byte[]?</c> like the ledger input projections; <c>PriorityCode</c> stays
/// null when the producer set no override, and so does the reconstructed request; <c>Id</c> is the producer insert
/// order (the identity key, the rowid on SQLite) the claim and the relay batch follow.
/// </summary>
[DbProjection]
internal sealed class ClaimOutboxRow
{
    public readonly Guid JobRef;
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly byte InputFormatId;
    public readonly byte[]? Input;
    public readonly string? IdempotencyKey;
    public readonly string? CorrelationKey;
    public readonly string? ConcurrencyKey;
    public readonly string? Lane;
    public readonly byte? PriorityCode;
    public readonly DateTime? NextRunAtUtc;
    public readonly int? DelaySeconds;
    public readonly string? TenantName;
    public readonly string? MetaJson;
    public readonly int FailureCount;
    public readonly long Id;

    public ClaimOutboxRow(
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
        string? MetaJson,
        int FailureCount,
        long Id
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
        this.MetaJson = MetaJson;
        this.FailureCount = FailureCount;
        this.Id = Id;
    }
}
