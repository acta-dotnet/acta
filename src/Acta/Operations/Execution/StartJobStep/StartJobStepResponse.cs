namespace Acta;

/// <summary>
/// The start decision plus the step fields the orchestration needs: the version for the record's CAS, the stored
/// result (ReplaySuccess), and the body's failure (Failed). The routine also answers the stored number of the
/// execution that started the row, null on a row an ordinary step's one write inserted.
/// </summary>
[DbProjection]
internal sealed class StartJobStepResponse
{
    public readonly StartJobStepOutcomeCode Outcome;
    public readonly long Version;
    public readonly byte ResultFormatId;
    public readonly byte[]? Result;
    public readonly string? FailureMessage;
    public readonly long? StartedExecutionNumber;

    public StartJobStepResponse(
        StartJobStepOutcomeCode Outcome,
        long Version,
        byte ResultFormatId,
        byte[]? Result,
        string? FailureMessage,
        long? StartedExecutionNumber
    )
    {
        this.Outcome = Outcome;
        this.Version = Version;
        this.ResultFormatId = ResultFormatId;
        this.Result = Result;
        this.FailureMessage = FailureMessage;
        this.StartedExecutionNumber = StartedExecutionNumber;
    }
}
