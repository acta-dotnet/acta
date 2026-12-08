namespace Acta;

/// <summary>
/// Validated <c>complete_job_step</c> inputs: the attempt's fence and the step's name, the outcome and result payload,
/// the failure of an at-most-once body, and the completion CAS token <c>ExpectedVersion</c>.
/// </summary>
internal sealed class CompleteJobStepCommand
{
    public readonly ExecutionFence Fence;
    public readonly string Name;
    public readonly bool Succeeded;
    public readonly byte ResultFormatId;
    public readonly byte[]? Result;
    public readonly string? FailureMessage;
    public readonly long ExpectedVersion;

    public CompleteJobStepCommand(
        ExecutionFence Fence,
        string Name,
        bool Succeeded,
        byte ResultFormatId,
        byte[]? Result,
        string? FailureMessage,
        long ExpectedVersion
    )
    {
        this.Fence = Fence;
        this.Name = Name;
        this.Succeeded = Succeeded;
        this.ResultFormatId = ResultFormatId;
        this.Result = Result;
        this.FailureMessage = FailureMessage;
        this.ExpectedVersion = ExpectedVersion;
    }
}
