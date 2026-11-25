namespace Acta;

/// <summary>
/// One row of <c>access_job_checkpoint</c>: the action outcome flag plus the value columns (NULL for
/// the write/exists/delete shapes and for a missing checkpoint).
/// </summary>
[DbProjection]
internal sealed record AccessJobCheckpointResponse(int Found, byte? ValueFormatId, byte[]? Value, long? Version);
