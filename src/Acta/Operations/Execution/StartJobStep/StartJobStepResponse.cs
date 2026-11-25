namespace Acta;

/// <summary>
/// The start decision plus the step fields the orchestration needs: the version for the completion CAS, the stored
/// result (ReplaySuccess), the body's failure (Failed), and the stored number of the execution that inserted the row.
/// </summary>
[DbProjection]
internal sealed record StartJobStepResponse(
    StartJobStepOutcomeCode Outcome,
    long Version,
    byte ResultFormatId,
    byte[]? Result,
    string? FailureMessage,
    long StartedExecutionNumber
);
