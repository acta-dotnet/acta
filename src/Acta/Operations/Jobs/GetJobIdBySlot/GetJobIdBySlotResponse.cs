namespace Acta;

/// <summary>The id of the definition's permanent slot job.</summary>
internal sealed class GetJobIdBySlotResponse
{
    public readonly long JobId;

    public GetJobIdBySlotResponse(long JobId)
    {
        this.JobId = JobId;
    }
}
