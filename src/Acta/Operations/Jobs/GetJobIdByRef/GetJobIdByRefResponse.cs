namespace Acta;

/// <summary>The id of the job carrying the ref.</summary>
internal sealed class GetJobIdByRefResponse
{
    public readonly long JobId;

    public GetJobIdByRefResponse(long JobId)
    {
        this.JobId = JobId;
    }
}
