namespace Acta;

/// <summary>One succeeded step of the job with its stored result, which is null for a step that returns none.</summary>
internal sealed class GetJobStepStateStep
{
    public readonly string StepName;
    public readonly byte ResultFormatId;
    public readonly byte[]? Result;

    public GetJobStepStateStep(string StepName, byte ResultFormatId, byte[]? Result)
    {
        this.StepName = StepName;
        this.ResultFormatId = ResultFormatId;
        this.Result = Result;
    }
}
