namespace Acta;

/// <summary>
/// One <c>alerts</c> row due for delivery: a first attempt, a due retry, or a due reminder for an incident still open.
/// Carries the notification content and the logical channel name; the transport resolves against the worker's
/// in-memory channel registry. <see cref="Version"/> is the row's version at selection, so a settlement that raced a
/// resolve or another settlement writes nothing. <see cref="Kind"/> decides whether settling this send schedules the
/// next reminder: an alert the engine raised tracks a condition Acta watches and re-notifies while it stays open; a
/// <c>Manual</c> one belongs to the handler that raised it.
/// </summary>
[DbProjection(ByName = true)]
internal sealed class DeliverableAlert
{
    public long AlertId { get; init; }
    public AlertSeverityCode Severity { get; init; }
    public AlertKindCode Kind { get; init; }
    public string Title { get; init; }
    public string Message { get; init; }
    public string? RunbookUrl { get; init; }
    public int OccurrenceCount { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public int RetryCount { get; init; }
    public string ChannelName { get; init; }
    public AlertRef AlertRef { get; init; }
    public JobRef? JobRef { get; init; }
    public long Version { get; init; }

    public DeliverableAlert(
        long AlertId,
        AlertSeverityCode Severity,
        AlertKindCode Kind,
        string Title,
        string Message,
        string? RunbookUrl,
        int OccurrenceCount,
        DateTime CreatedAtUtc,
        int RetryCount,
        string ChannelName,
        AlertRef AlertRef,
        JobRef? JobRef,
        long Version
    )
    {
        this.AlertId = AlertId;
        this.Severity = Severity;
        this.Kind = Kind;
        this.Title = Title;
        this.Message = Message;
        this.RunbookUrl = RunbookUrl;
        this.OccurrenceCount = OccurrenceCount;
        this.CreatedAtUtc = CreatedAtUtc;
        this.RetryCount = RetryCount;
        this.ChannelName = ChannelName;
        this.AlertRef = AlertRef;
        this.JobRef = JobRef;
        this.Version = Version;
    }
}
