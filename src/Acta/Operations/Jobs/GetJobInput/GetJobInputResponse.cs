namespace Acta;

/// <summary>
/// The stored input payload of a job, as enqueued or last updated, returned by
/// <see cref="IJobs.GetInputAsync(JobLookup, CancellationToken)"/>.
/// </summary>
public sealed class GetJobInputResponse
{
    public JobPayload Input { get; init; }

    public GetJobInputResponse(JobPayload Input)
    {
        this.Input = Input;
    }
}
