namespace Acta;

/// <summary>
/// Every step row of the job, a succeeded one with its stored result payload, and the job's reset count, which a step's
/// idempotency key is made from.
/// </summary>
internal sealed class GetJobStepStateResponse
{
    public IReadOnlyList<GetJobStepStateStep> Steps { get; init; }
    public long ResetCount { get; init; }

    public GetJobStepStateResponse(IReadOnlyList<GetJobStepStateStep> Steps, long ResetCount)
    {
        this.Steps = Steps;
        this.ResetCount = ResetCount;
    }
}
