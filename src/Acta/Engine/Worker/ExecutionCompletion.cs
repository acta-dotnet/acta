namespace Acta;

/// <summary>How one execution ended, as the admission gates, the handler, or the executor leave it for the finalizer.</summary>
internal sealed record ExecutionCompletion(CompletionKind Outcome)
{
    /// <summary>Why the attempt ended as it did, from the <see cref="EventReason"/> vocabulary; null when nothing needs saying.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// What the failure names beside its reason, as JSON members to append after it: the signal whose wait timed out, which
    /// a restart reads, and the step that failed. Names only, so the text needs no escaping.
    /// </summary>
    public string? ReasonFacts { get; init; }

    public string? ReasonMessage { get; init; }

    public byte ResultFormatId { get; init; }

    public ReadOnlyMemory<byte> Result { get; init; }

    public int? RescheduleDelaySeconds { get; init; }

    public DateTime? RescheduleResumeAtUtc { get; init; }

    public string? WaitSignalName { get; init; }

    public JobStatusCode? HandlerStatusCode { get; init; }

    public int DurationMs { get; init; }

    /// <summary>
    /// The exception the handler let escape, which the finalizer logs with what its write does with the failure; never
    /// written to the database.
    /// </summary>
    public Exception? HandlerException { get; init; }

    /// <summary>A deliberate terminal or hold: the target status overrides the outcome's, and the budget stays untouched.</summary>
    public static ExecutionCompletion Terminal(CompletionKind outcome, string reason, string? message, JobStatusCode status) =>
        new(outcome)
        {
            Reason = reason,
            ReasonMessage = message.Truncate(ActaTextLimits.EventMessage),
            HandlerStatusCode = status,
        };
}
