namespace Acta;

/// <summary>
/// A job's stored input with the job's namespace and name, which a typed read checks the input type against. The input
/// buffer is NULL for a no-input job.
/// </summary>
[DbProjection]
internal sealed class GetJobInputRow
{
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly byte FormatId;
    public readonly byte[]? Input;

    public GetJobInputRow(string JobNamespace, string JobName, byte FormatId, byte[]? Input)
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.FormatId = FormatId;
        this.Input = Input;
    }

    public JobPayloadFormat Format => JobPayloadFormat.ForId(FormatId);

    public JobPayload Payload => JobPayload.Trusted(Format, Input ?? []);
}
