namespace Acta;

/// <summary>
/// Filters and paging for <see cref="IAlerts.ListAsync"/>; alerts are ordered newest first (created_at_utc descending,
/// id descending). <c>Job</c> restricts to the alerts attached to that job, none when it is not there; <c>AcknowledgedOnly</c>
/// null returns every alert, true the acknowledged and false the unacknowledged; <c>PageSize</c> null defaults to 50 and values
/// above 100 clamp; <c>Cursor</c> is the previous page's <see cref="IPagedResponse{T}.NextCursor"/>.
/// </summary>
public sealed record ListAlertsQuery(
    string? JobNamespace = null,
    JobLookup? Job = null,
    bool? UnresolvedOnly = null,
    AlertSeverity? SeverityAtLeast = null,
    AlertDeliveryStatus? DeliveryStatus = null,
    bool? AcknowledgedOnly = null,
    int? PageSize = null,
    string? Cursor = null,
    bool IncludeTotal = false
)
{
    /// <summary>
    /// Only the alerts raised with exactly this deduplication key, open and resolved. A key belongs to a namespace, so
    /// <see cref="JobNamespace"/> is required with it; without one the call throws <see cref="InvalidQueryException"/>. A blank key filters nothing.
    /// </summary>
    public string? DeduplicationKey { get; init; }
}
