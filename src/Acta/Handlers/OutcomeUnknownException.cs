namespace Acta;

/// <summary>
/// Acta throws this when a step's commit throws. The attempt ends even if the handler catches it. The next
/// attempt checks the record and replays a stored success. A pending at-most-once step is interrupted.
/// Throw it from the body when an outside effect is uncertain, such as a payment whose answer never came.
/// Under at-most-once, even a wrapped exception leaves the step started and raises <see cref="StepInterruptedException"/>.
/// Reconcile with the provider by a stable reference. Otherwise the job's retry policy applies.
/// </summary>
public sealed class OutcomeUnknownException : ActaException
{
    internal string? StepName { get; init; }

    /// <summary>An outcome the body cannot know, described by <paramref name="message"/>.</summary>
    public OutcomeUnknownException(string message)
        : base(message) { }

    /// <summary>An outcome the body cannot know, described by <paramref name="message"/>, caused by <paramref name="innerException"/>.</summary>
    public OutcomeUnknownException(string message, Exception? innerException)
        : base(message, innerException) { }
}
