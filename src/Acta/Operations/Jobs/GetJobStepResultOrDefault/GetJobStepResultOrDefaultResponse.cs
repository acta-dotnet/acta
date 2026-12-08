namespace Acta;

/// <summary>The result a job's step recorded, in the format it was stored in.</summary>
internal sealed class GetJobStepResultOrDefaultResponse
{
    public readonly JobPayload Value;

    public GetJobStepResultOrDefaultResponse(JobPayload Value)
    {
        this.Value = Value;
    }
}
