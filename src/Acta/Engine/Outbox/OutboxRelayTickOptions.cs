namespace Acta;

/// <summary>Per-tick relay configuration resolved from the source registration and worker options.</summary>
internal sealed class OutboxRelayTickOptions
{
    public readonly string SourceName;
    public readonly int QuarantineThreshold;
    public readonly int LeaseTtlSeconds;
    public readonly int MaxInlinePayloadBytes;

    public OutboxRelayTickOptions(string SourceName, int QuarantineThreshold, int LeaseTtlSeconds, int MaxInlinePayloadBytes)
    {
        this.SourceName = SourceName;
        this.QuarantineThreshold = QuarantineThreshold;
        this.LeaseTtlSeconds = LeaseTtlSeconds;
        this.MaxInlinePayloadBytes = MaxInlinePayloadBytes;
    }
}
