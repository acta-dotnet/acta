namespace Acta;

/// <summary>A jobs_state row's result with the job's namespace and name, which a typed read checks the result type against.</summary>
[DbProjection]
internal sealed class GetJobResultRow
{
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly byte FormatId;
    public readonly ReadOnlyMemory<byte> Data;

    public GetJobResultRow(string JobNamespace, string JobName, byte FormatId, ReadOnlyMemory<byte> Data)
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.FormatId = FormatId;
        this.Data = Data;
    }

    public JobPayloadFormat Format => JobPayloadFormat.ForId(FormatId);

    public JobPayload Payload => JobPayload.Trusted(Format, Data);
}
