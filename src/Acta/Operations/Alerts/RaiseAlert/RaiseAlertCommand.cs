namespace Acta;

/// <summary>
/// Validated alert raise; construct via <see cref="Create"/> so channel canonicalization, deduplication-key
/// normalization, and bounded-prose truncation happen once, identically for every caller.
/// </summary>
internal sealed class RaiseAlertCommand
{
    public readonly string JobNamespace;
    public readonly long? JobId;
    public readonly AlertSeverityCode Severity;
    public readonly AlertKindCode Kind;
    public readonly string Title;
    public readonly string Message;
    public readonly string ChannelName;
    public readonly AlertDeliveryStatusCode DeliveryStatus;
    public readonly string? DeduplicationKey;
    public readonly long? SourceExecutionNumber;
    public readonly Guid AlertRef;
    public readonly ExecutionFence? Fence;

    public RaiseAlertCommand(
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
        this.JobNamespace = JobNamespace;
        this.JobId = JobId;
        this.Severity = Severity;
        this.Kind = Kind;
        this.Title = Title;
        this.Message = Message;
        this.ChannelName = ChannelName;
        this.DeliveryStatus = DeliveryStatus;
        this.DeduplicationKey = DeduplicationKey;
        this.SourceExecutionNumber = SourceExecutionNumber;
        this.AlertRef = AlertRef;
        this.Fence = Fence;
    }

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
        long? sourceExecutionNumber,
        ExecutionFence? fence = null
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
            Acta.AlertRef.New().Value,
            fence
        );
    }

    /// <summary>
    /// An alert a job's own code raises, <c>Manual</c> from <c>JobContext.AlertAsync</c> or <c>Condition</c> from a
    /// system job: the <c>default</c> channel when none is named, and no projected event behind it, so it always
    /// applies and never moves the projection high-water mark. A null deduplication key always inserts; a non-null
    /// key collapses onto the one open row carrying it, and opens a fresh row once that one is resolved.
    /// </summary>
    public static RaiseAlertCommand Direct(
        string jobNamespace,
        long jobId,
        AlertKindCode kind,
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
            kind,
            title,
            message,
            channelName ?? "default",
            AlertDeliveryStatusCode.Pending,
            deduplicationKey,
            sourceExecutionNumber: null,
            fence: fence
        );
}
