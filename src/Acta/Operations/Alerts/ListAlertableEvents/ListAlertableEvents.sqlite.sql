SELECT
    e.event_id,
    e.created_at_utc,
    e.entity_id AS job_id,
    j.job_ref,
    jd.definition_name AS job_name,
    jd.alert_profile_code_effective AS alert_profile,
    jd.alert_channel_name_effective AS alert_channel_name,
    e.event_code,
    e.execution_number,
    e.event_message,
    e.details_format_id,
    e.details,
    0 AS superseded
FROM {{schema}}.events e
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = e.definition_id
LEFT JOIN {{schema}}.jobs j ON j.job_id = e.entity_id
WHERE
    e.namespace_id = @p_namespace_id
    AND jd.alert_profile_code_effective <> 10 /* AlertProfile.None */
    /* Cursored by (created_at_utc, execution_number, event_id), never by id alone: the stamp is set inside the
       writing transaction and the id at insert, so a slow writer commits a low stamp under a high id and an id
       cursor would step over its neighbour for good. */
    /* Every alertable row is visible once its stamp is behind the horizon. */
    /* One writer at a time keeps SQLite out of that race, and the walk is written once for all three.
       created_at_utc, and both instant parameters the dialect binds against it, are epoch milliseconds. */
    AND e.created_at_utc <= @p_horizon_utc
    AND e.created_at_utc >= @p_cursor_utc
    AND (
        e.created_at_utc > @p_cursor_utc
        OR (e.created_at_utc = @p_cursor_utc AND e.execution_number > @p_cursor_execution_number)
        OR (
            e.created_at_utc = @p_cursor_utc
            AND e.execution_number = @p_cursor_execution_number
            AND e.event_id > @p_cursor_event_id
        )
    )
    -- A success resolves only its own job's failures, and a first attempt follows none, so only a retry's success is
    -- indexed as alertable or read here; at Audit every first-attempt success stays out of the index and the
    -- projector's path.
    AND e.entity_code = 4 /* EntityKind.Job */
    AND (e.event_code IN (9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */)
        OR (e.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND e.execution_number > 1))
ORDER BY e.created_at_utc, e.execution_number, e.event_id
LIMIT @p_alert_batch_size;
