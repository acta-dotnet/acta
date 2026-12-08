namespace Acta;

/// <summary>Per-row quarantine outcome: the row's own consumed failure count and bounded error.</summary>
internal readonly struct OutboxQuarantine
{
    public readonly Guid JobRef;
    public readonly int FailureCount;
    public readonly string? LastError;

    public OutboxQuarantine(Guid JobRef, int FailureCount, string? LastError)
    {
        this.JobRef = JobRef;
        this.FailureCount = FailureCount;
        this.LastError = LastError;
    }
}
