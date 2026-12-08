namespace Acta;

/// <summary>
/// The result payload a job stored, returned by <see cref="IJobs.GetResultAsync(JobLookup, CancellationToken)"/>.
/// </summary>
public sealed class GetJobResultResponse
{
    public JobPayload Result { get; init; }

    public GetJobResultResponse(JobPayload Result)
    {
        this.Result = Result;
    }
}
