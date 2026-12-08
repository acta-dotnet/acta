namespace Acta;

/// <summary>
/// One row of <c>access_job_checkpoint</c>: the action outcome flag plus the value columns (NULL for
/// the write/exists/delete shapes and for a missing checkpoint).
/// </summary>
[DbProjection]
internal sealed class AccessJobCheckpointResponse
{
    public readonly int Found;
    public readonly byte? ValueFormatId;
    public readonly byte[]? Value;
    public readonly long? Version;

    public AccessJobCheckpointResponse(int Found, byte? ValueFormatId, byte[]? Value, long? Version)
    {
        this.Found = Found;
        this.ValueFormatId = ValueFormatId;
        this.Value = Value;
        this.Version = Version;
    }
}
