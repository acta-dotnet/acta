namespace Acta;

/// <summary>
/// The job's step rows as a later execution replays them: the succeeded steps the read kept, each with its stored result,
/// the names of every other row, which <c>start_job_step</c> answers, and the job's reset count, which a step's record
/// lands under.
/// </summary>
internal sealed class GetJobStepStateResponse
{
    public IReadOnlyList<GetJobStepStateStep> Steps { get; init; }
    public IReadOnlyList<string> Stored { get; init; }
    public long ResetCount { get; init; }

    public GetJobStepStateResponse(IReadOnlyList<GetJobStepStateStep> Steps, IReadOnlyList<string> Stored, long ResetCount)
    {
        this.Steps = Steps;
        this.Stored = Stored;
        this.ResetCount = ResetCount;
    }
}
