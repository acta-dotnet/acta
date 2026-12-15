namespace Acta;

/// <summary>The Alerts operations: <see cref="IAlerts"/> for applications, plus the engine's calls.</summary>
internal sealed class AlertsOperations(
    AcknowledgeAlertHandler acknowledgeAlert,
    ResolveAlertHandler resolveAlert,
    ListAlertsHandler listAlerts,
    GetAlertHandler getAlert,
    RaiseAlertHandler raiseAlert,
    ListAlertableEventsHandler listAlertableEvents,
    ListDeliverableAlertsHandler listDeliverableAlerts,
    UpdateAlertDeliveryHandler updateAlertDelivery,
    ResolveAlertsHandler resolveAlerts,
    GetAlertFloorHandler getAlertFloor,
    ListPoisonAlertEventsHandler listPoisonAlertEvents,
    GetAlertRefByDeduplicationKeyHandler getAlertRefByDeduplicationKey
) : ActorOperations<AlertsOperations>, IAlerts
{
    /// <summary>The namespace's open alert holding the canonical key, which a handler's resolve by key resolves.</summary>
    internal async Task<AlertRef?> GetAlertRefByDeduplicationKeyAsync(int namespaceId, string deduplicationKey, CancellationToken ct) =>
        (
            await getAlertRefByDeduplicationKey.HandleAsync(new GetAlertRefByDeduplicationKeyQuery(namespaceId, deduplicationKey), ct)
        )?.AlertRef;

    /// <summary>
    /// What the namespace's <c>sys.alerts</c> projector has consumed: its cursor and the poison events it skipped and
    /// still owes a replay. Retention keeps every alert-required event past it, and its job.
    /// </summary>
    internal Task<GetAlertFloorResponse> GetAlertFloorAsync(int namespaceId, CancellationToken ct) =>
        getAlertFloor.HandleAsync(new GetAlertFloorQuery(NamespaceId: namespaceId), ct);

    /// <summary>The skipped events still in the event history, each marked when a later attempt's success of its job supersedes it.</summary>
    internal Task<ListPoisonAlertEventsResponse> ListPoisonAlertEventsAsync(int namespaceId, string poisonJson, CancellationToken ct) =>
        listPoisonAlertEvents.HandleAsync(new ListPoisonAlertEventsQuery(namespaceId, poisonJson), ct);

    public Task<AcknowledgeAlertResponse> AcknowledgeAsync(
        AlertRef alertRef,
        string? reasonMessage = null,
        CancellationToken ct = default
    ) => acknowledgeAlert.HandleAsync(new AcknowledgeAlertCommand(alertRef, reasonMessage, Actor), ct);

    public Task<ResolveAlertResponse> ResolveAsync(AlertRef alertRef, string? reasonMessage = null, CancellationToken ct = default) =>
        resolveAlert.HandleAsync(new ResolveAlertCommand(alertRef, reasonMessage, Actor), ct);

    internal Task<ResolveAlertResponse> ResolveAlertAsync(
        AlertRef alertRef,
        string? reasonMessage,
        ExecutionFence fence,
        CancellationToken ct
    ) => resolveAlert.HandleAsync(new ResolveAlertCommand(alertRef, reasonMessage, Actor, fence), ct);

    public Task<ListAlertsResponse> ListAsync(ListAlertsQuery? query = null, CancellationToken ct = default) =>
        listAlerts.HandleAsync(query ?? new ListAlertsQuery(), ct);

    public Task<GetAlertResponse?> GetAsync(AlertRef alertRef, CancellationToken ct = default) =>
        getAlert.HandleAsync(new GetAlertQuery(alertRef), ct);

    /// <summary>
    /// Persists one alert and returns its post-raise occurrence. A null deduplication key always inserts; a
    /// key names an incident holding at most one open row, which a repeat increments while it is open and a
    /// resolution closes, so the next raise opens a fresh row with a fresh ref. A raise never undoes a
    /// resolution, and a replayed <c>SourceExecutionNumber</c> neither inflates a count nor reopens an incident. An
    /// unknown job id throws <see cref="ArgumentException"/>.
    /// </summary>
    internal Task<RaiseAlertResponse> RaiseAlertAsync(RaiseAlertCommand command, CancellationToken ct) =>
        raiseAlert.HandleAsync(command, ct);

    /// <summary>
    /// How far behind the database clock the alertable-event read stops, so every alertable row stamped at or
    /// before that instant has committed; the caller sees it as latency between an event landing and the
    /// pass that projects it, and as the instant an empty read may checkpoint to.
    /// </summary>
    internal TimeSpan SafeHorizonLag => listAlertableEvents.SafeHorizonLag;

    /// <summary>
    /// Reads the namespace's alert-relevant <c>events</c> rows past the <c>sys.alerts</c> cursor and stamped
    /// at or before <paramref name="horizonUtc"/>, ordered by (created_at_utc, execution_number, id); the cursor is
    /// that same position. Stamps, not ids, order the walk: the stamp is set inside the writing transaction and the id
    /// at insert, so a slow writer commits a low stamp under a high id that an id-only cursor would skip.
    /// </summary>
    internal Task<ListAlertableEventsResponse> ListAlertableEventsAsync(
        int namespaceId,
        AlertsCursor cursor,
        int batchSize,
        DateTime horizonUtc,
        CancellationToken ct
    ) => listAlertableEvents.HandleAsync(new ListAlertableEventsQuery(namespaceId, cursor, batchSize, horizonUtc), ct);

    /// <summary>
    /// Reads the namespace's unresolved alerts due for delivery, both arms keyed off <c>retry_after_utc</c>:
    /// Pending and Retrying once it has elapsed or is unset, Delivered and Failed once the reminder their
    /// settlement scheduled is due; Suppressed is never reminded. Not <c>modified_at_utc</c>: every repeat
    /// re-stamps it, so a job failing faster than the reminder interval would never be reminded. Resolved
    /// rows are never sent; an attempt already in flight may still complete. An automatic alert is held while a
    /// newer retry success of its job lies past <paramref name="cursor"/>, for the pass that projects it to resolve.
    /// </summary>
    internal Task<ListDeliverableAlertsResponse> ListDeliverableAlertsAsync(
        int namespaceId,
        int batchSize,
        AlertsCursor cursor,
        DeliverableAlert? after,
        CancellationToken ct
    ) => listDeliverableAlerts.HandleAsync(new ListDeliverableAlertsQuery(namespaceId, batchSize, cursor, after), ct);

    /// <summary>
    /// Records one delivery attempt's outcome (status, retry count, and <c>retry_after_utc</c>: the next retry
    /// on a retryable failure, the next reminder on a settled one), compare-and-swap on the version delivery
    /// selected. False means the row moved meanwhile (resolved, or settled by another worker); the newer
    /// state stands. A re-fire after resolution is a different row, so it never loses this race.
    /// </summary>
    internal Task<UpdateAlertDeliveryResponse> UpdateAlertDeliveryAsync(
        long alertId,
        long expectedVersion,
        AlertDeliveryStatus status,
        int retryCount,
        DateTime? retryAfterUtc,
        CancellationToken ct
    ) => updateAlertDelivery.HandleAsync(new UpdateAlertDeliveryCommand(alertId, expectedVersion, status, retryCount, retryAfterUtc), ct);

    /// <summary>
    /// Resolves one job's open automatic failure alerts whose projection mark precedes
    /// <paramref name="sourceExecutionNumber"/>, the attempt of the success or final failure driving it; a replay behind a
    /// later failure, or a second success, closes nothing. Closing settles delivery: Pending and Retrying become Suppressed
    /// and <c>retry_after_utc</c> is cleared, while a Delivered, Failed, or Suppressed row keeps the status that
    /// records what happened.
    /// </summary>
    internal Task ResolveAlertsAsync(int namespaceId, long jobId, long sourceExecutionNumber, CancellationToken ct) =>
        resolveAlerts.HandleAsync(new ResolveAlertsCommand(namespaceId, jobId, sourceExecutionNumber), ct);
}
