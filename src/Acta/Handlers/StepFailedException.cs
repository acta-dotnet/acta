namespace Acta;

/// <summary>
/// A step failed for good. An at-most-once body that threw leaves a failed row. A result that cannot be
/// recorded can leave a pending start or no row at all. Missing JSON metadata and an overlapping call
/// with the same name fail before the body runs. Ending the transaction or leaving changes or
/// staged jobs unsaved prevents success. Left uncaught this exception fails the job
/// at once (<c>non-retryable-exception</c>). Only a recorded failure rethrows on replay until restart.
/// </summary>
public sealed class StepFailedException : ActaException
{
    public StepFailedException(string stepName, string? lastReasonMessage)
        : this(stepName, lastReasonMessage, innerException: null) { }

    internal StepFailedException(string stepName, string? lastReasonMessage, Exception? innerException)
        : base($"Step '{stepName}' failed for good: {lastReasonMessage ?? "no reason recorded"}.", innerException)
    {
        StepName = stepName;
        LastReasonMessage = lastReasonMessage;
    }

    /// <summary>The name of the step that failed.</summary>
    public string StepName { get; }

    /// <summary>Operator-readable message of why the step failed.</summary>
    public string? LastReasonMessage { get; }
}
