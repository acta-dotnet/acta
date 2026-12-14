namespace Acta;

/// <summary>One step row of the job, in SELECT order: only a succeeded one holds a result.</summary>
internal sealed class GetJobStepStateStep
{
    public readonly string StepName;
    public readonly StepStatusCode Status;
    public readonly byte ResultFormatId;
    public readonly byte[]? Result;

    public GetJobStepStateStep(string StepName, StepStatusCode Status, byte ResultFormatId, byte[]? Result)
    {
        this.StepName = StepName;
        this.Status = Status;
        this.ResultFormatId = ResultFormatId;
        this.Result = Result;
    }
}
