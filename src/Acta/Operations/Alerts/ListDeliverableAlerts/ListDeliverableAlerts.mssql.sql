SELECT TOP (@p_alert_batch_size)
    a.alert_id,
    a.alert_severity_code AS severity,
    a.alert_kind_code AS kind,
    a.title,
    a.alert_message AS message,
    jd.runbook_url_effective AS runbook_url,
    a.occurrence_count,
    a.created_at_utc,
    a.retry_count,
    a.channel_name,
    a.alert_ref,
    a.job_ref,
    a.version
FROM (
    /* Each arm is its own seek on ix_alerts_delivery_due. One read of both arms seeks the namespace alone, and so reads
       every alert the namespace holds. */
    /* Arm 1 - first attempt or a due retry. */
    SELECT p.alert_id
    FROM {{schema}}.alerts p WITH (FORCESEEK (ix_alerts_delivery_due (namespace_id, delivery_status_code)))
    WHERE
        p.namespace_id = @p_namespace_id
        AND p.delivery_status_code IN (10 /* AlertDeliveryStatusCode.Pending */, 20 /* AlertDeliveryStatusCode.Retrying */)
        AND (p.retry_after_utc IS NULL OR p.retry_after_utc <= SYSUTCDATETIME())
    UNION ALL
    /* Arm 2 - reminder. Delivery settled, the incident did not, and the instant that settlement
       scheduled has come. Failed is included so a send that failed cannot silence an open incident;
       Suppressed is not, because re-sending would only re-take the channel's routing decision. */
    SELECT d.alert_id
    FROM {{schema}}.alerts d WITH (FORCESEEK (ix_alerts_delivery_due (namespace_id, delivery_status_code, retry_after_utc)))
    WHERE
        d.namespace_id = @p_namespace_id
        AND d.delivery_status_code IN (100 /* AlertDeliveryStatusCode.Delivered */, 200 /* AlertDeliveryStatusCode.Failed */)
        /* Cast to the column's type: against SYSUTCDATETIME()'s own, only one status at a time seeks to the instant. */
        AND d.retry_after_utc <= CAST(SYSUTCDATETIME() AS datetime2(3))
) due
INNER JOIN {{schema}}.alerts a WITH (FORCESEEK)
    ON a.alert_id = due.alert_id
LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK)
    ON j.job_id = a.job_id
LEFT JOIN {{schema}}.definitions jd WITH (FORCESEEK)
    ON jd.definition_id = j.definition_id
WHERE
    /* A resolved incident is never delivered again, on either arm: the condition cleared, so the
       notification it was about is stale. */
    a.resolved_at_utc IS NULL
    AND (
        a.created_at_utc > @p_after_created_at_utc
        OR (a.created_at_utc = @p_after_created_at_utc AND a.alert_id > @p_after_alert_id)
    )
    /* A recovery past the projector's cursor holds the automatic alert it will resolve: the job's retry success, read
       as the projector reads it, of a later attempt than the alert's mark. The projection lags by its horizon, so without
       this a failure that healed inside that lag is sent before the pass that reaches its recovery closes it. */
    AND NOT EXISTS (
        SELECT 1
        FROM {{schema}}.events s WITH (FORCESEEK (ix_events_entity_timeline (entity_code, entity_id)))
        WHERE
            a.alert_kind_code IN (
                10 /* AlertKindCode.FirstFailure */, 20 /* AlertKindCode.ThresholdReached */, 30 /* AlertKindCode.FinalFailure */
            )
            AND s.entity_code = 4 /* EntityCode.Job */
            AND s.entity_id = a.job_id
            AND s.created_at_utc >= @p_cursor_utc
            AND (
                s.created_at_utc > @p_cursor_utc
                OR s.execution_number > @p_cursor_execution_number
                OR (s.execution_number = @p_cursor_execution_number AND s.event_id > @p_cursor_event_id)
            )
            AND s.event_code = 11 /* EventCode.JobExecutionSucceeded */
            AND s.execution_number > 1
            AND s.execution_number > a.last_projected_execution_number
    )
ORDER BY a.created_at_utc, a.alert_id;
