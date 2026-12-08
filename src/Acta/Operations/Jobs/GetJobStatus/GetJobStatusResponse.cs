namespace Acta;

/// <summary>A job's current status, returned by <see cref="IJobs.GetStatusAsync"/>.</summary>
public sealed class GetJobStatusResponse
{
    /// <summary>The job's current status.</summary>
    public JobStatusCode Status { get; init; }

    public GetJobStatusResponse(JobStatusCode Status)
    {
        this.Status = Status;
    }
}
