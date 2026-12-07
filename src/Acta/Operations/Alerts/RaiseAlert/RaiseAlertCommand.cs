namespace Acta;

/// <summary>
/// Validated alert raise; construct via <see cref="Create"/> so channel canonicalization, deduplication-key
/// normalization, and bounded-prose truncation happen once, identically for every caller.
/// </summary>
internal sealed record RaiseAlertCommand(
    string JobNamespace,
    long? JobId,
    AlertSeverityCode Severity,
    AlertKindCode Kind,
    string Title,
    string Message,
    string ChannelName,
    AlertDeliveryStatusCode DeliveryStatus,
    string? DeduplicationKey,
    long? SourceExecutionNumber,
    Guid AlertRef,
    ExecutionFence? Fence = null
)
{
    public static RaiseAlertCommand Create(
        string jobNamespace,
        long? jobId,
        AlertSeverityCode severity,
        AlertKindCode kind,
        string title,
        string message,
        string channelName,
        AlertDeliveryStatusCode deliveryStatus,
        string? deduplicationKey,
        long? sourceExecutionNumber
    )
    {
        channelName = NameSyntax.Canonicalize(channelName, nameof(channelName), maxLength: TextLimits.AlertChannelName);
        if (deduplicationKey is not null)
        {
            deduplicationKey = KeySyntax.Canonicalize(deduplicationKey, nameof(deduplicationKey), ActaTextLimits.AlertDeduplicationKey);
        }

        return new RaiseAlertCommand(
            jobNamespace,
            jobId,
            severity,
            kind,
            title.Truncate(ActaTextLimits.AlertTitle)!,
            message.Truncate(ActaTextLimits.AlertMessage)!,
            channelName,
            deliveryStatus,
            deduplicationKey.Truncate(ActaTextLimits.AlertDeduplicationKey),
            sourceExecutionNumber,
            // The candidate public ref is minted here so every caller carries one; the raise consumes it
            // only when the upsert actually inserts, so one incident keeps one ref across every repeat it
            // absorbs and the next incident on the same key gets a new one.
            Acta.AlertRef.New().Value
        );
    }

    /// <summary>
    /// A handler's own <c>JobContext.AlertAsync</c>: the kind <c>Manual</c>, the <c>default</c> channel when
    /// none is named, and no projected event behind it, so it always applies and never moves the projection
    /// high-water mark. A null deduplication key always inserts; a non-null key collapses onto the one open
    /// row carrying it, and opens a fresh row once that one is resolved.
    /// </summary>
    public static RaiseAlertCommand Manual(
        string jobNamespace,
        long jobId,
        AlertSeverityCode severity,
        string title,
        string message,
        string? channelName,
        string? deduplicationKey,
        ExecutionFence? fence = null
    ) =>
        Create(
            jobNamespace,
            jobId,
            severity,
            AlertKindCode.Manual,
            title,
            message,
            channelName ?? "default",
            AlertDeliveryStatusCode.Pending,
            deduplicationKey,
            sourceExecutionNumber: null
        ) with
        {
            Fence = fence,
        };
}
