namespace Acta;

/// <summary>
/// Validated <c>record_job_step</c> inputs: the attempt's fence and the step's name, the outcome and result payload,
/// the failure of an at-most-once body, and the record's CAS token <c>ExpectedVersion</c>, which an ordinary step with
/// no start row has none of. The record lands only while the job's reset count is still <c>ResetCount</c>.
/// </summary>
internal sealed class RecordJobStepCommand
{
    public readonly ExecutionFence Fence;
    public readonly string Name;
    public readonly bool Succeeded;
    public readonly byte ResultFormatId;
    public readonly byte[]? Result;
    public readonly string? FailureMessage;
    public readonly long? ExpectedVersion;
    public readonly long ResetCount;

    public RecordJobStepCommand(
        ExecutionFence Fence,
        string Name,
        bool Succeeded,
        byte ResultFormatId,
        byte[]? Result,
        string? FailureMessage,
        long? ExpectedVersion,
        long ResetCount = 0
    )
    {
        this.Fence = Fence;
        this.Name = Name;
        this.Succeeded = Succeeded;
        this.ResultFormatId = ResultFormatId;
        this.Result = Result;
        this.FailureMessage = FailureMessage;
        this.ExpectedVersion = ExpectedVersion;
        this.ResetCount = ResetCount;
    }
}
