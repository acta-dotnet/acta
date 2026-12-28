using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One alert. retryCount counts the attempts of the current send series, which a delivered send ends, and retryAfterUtc is the earliest
/// time the alert may be sent again.
/// </summary>
public sealed class GetAlertResponse
{
    /// <summary>The alert's ref; on a named ledger, its address.</summary>
    public AlertRef AlertRef { get; init; }

    /// <summary>The alert's internal id; the JSON omits it and carries alertRef.</summary>
    [JsonIgnore]
    public long AlertId { get; init; }

    /// <summary>The namespace the alert belongs to.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The internal id of the job the alert is about; the JSON omits it and carries jobRef.</summary>
    [JsonIgnore]
    public long? JobId { get; init; }

    /// <summary>The ref of the job the alert is about, when it is about a job.</summary>
    public JobRef? JobRef { get; init; }

    /// <summary>The alert's severity.</summary>
    public AlertSeverity Severity { get; init; }

    /// <summary>What raised the alert.</summary>
    public AlertKind Kind { get; init; }

    /// <summary>The alert's short title.</summary>
    public string Title { get; init; }

    /// <summary>The alert's message.</summary>
    public string Message { get; init; }

    /// <summary>The name of the alert channel the alert is delivered through.</summary>
    public string ChannelName { get; init; }

    /// <summary>How many times the incident has been raised while this alert was open.</summary>
    public int OccurrenceCount { get; init; }

    /// <summary>When the alert was resolved, in UTC; null while it is open.</summary>
    public DateTime? ResolvedAtUtc { get; init; }

    /// <summary>Where delivery of the alert to its channel stands.</summary>
    public AlertDeliveryStatus DeliveryStatus { get; init; }

    /// <summary>How many delivery attempts have failed so far.</summary>
    public int RetryCount { get; init; }

    /// <summary>When the alert is sent again, in UTC: a failed send's retry, or, once a send settles an unresolved alert, its reminder one <c>AlertReminderInterval</c> out; null when nothing is scheduled.</summary>
    public DateTime? RetryAfterUtc { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>When the alert was acknowledged, in UTC; null while it has not been.</summary>
    public DateTime? AcknowledgedAtUtc { get; init; }

    /// <summary>
    /// The deduplication key the alert was raised with: raises of one key share one open alert. Null for an alert raised without
    /// one. A key that starts with <c>auto:</c> or <c>sys.</c> is Acta's own.
    /// </summary>
    public string? DeduplicationKey { get; init; }

    public GetAlertResponse(
        AlertRef AlertRef,
        long AlertId,
        string JobNamespace,
        long? JobId,
        JobRef? JobRef,
        AlertSeverity Severity,
        AlertKind Kind,
        string Title,
        string Message,
        string ChannelName,
        int OccurrenceCount,
        DateTime? ResolvedAtUtc,
        AlertDeliveryStatus DeliveryStatus,
        int RetryCount,
        DateTime? RetryAfterUtc,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        DateTime? AcknowledgedAtUtc
    )
    {
        this.AlertRef = AlertRef;
        this.AlertId = AlertId;
        this.JobNamespace = JobNamespace;
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.Severity = Severity;
        this.Kind = Kind;
        this.Title = Title;
        this.Message = Message;
        this.ChannelName = ChannelName;
        this.OccurrenceCount = OccurrenceCount;
        this.ResolvedAtUtc = ResolvedAtUtc;
        this.DeliveryStatus = DeliveryStatus;
        this.RetryCount = RetryCount;
        this.RetryAfterUtc = RetryAfterUtc;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.AcknowledgedAtUtc = AcknowledgedAtUtc;
    }
}
