namespace Acta;

/// <summary>A job's current status, returned by <see cref="IJobs.GetStatusAsync"/>.</summary>
public sealed class GetJobStatusResponse
{
    /// <summary>The job's current status.</summary>
    public JobStatus Status { get; init; }

    public GetJobStatusResponse(JobStatus Status)
    {
        this.Status = Status;
    }
}
