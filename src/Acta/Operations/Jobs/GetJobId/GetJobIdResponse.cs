namespace Acta;

/// <summary>The internal id a <see cref="JobLookup"/> resolves to, returned by <see cref="IJobs.GetIdAsync"/>.</summary>
public sealed class GetJobIdResponse
{
    public long JobId { get; init; }

    public GetJobIdResponse(long JobId)
    {
        this.JobId = JobId;
    }
}
