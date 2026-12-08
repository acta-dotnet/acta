namespace Acta;

/// <summary>A <c>checkpoints</c> row's stored format id, bytes, and version: a variable, or a pending outbox command whose version feeds the consume CAS.</summary>
[DbProjection]
internal sealed class CheckpointValue
{
    public readonly byte ValueFormatId;
    public readonly byte[] Value;
    public readonly long Version;

    public CheckpointValue(byte ValueFormatId, byte[] Value, long Version)
    {
        this.ValueFormatId = ValueFormatId;
        this.Value = Value;
        this.Version = Version;
    }
}
