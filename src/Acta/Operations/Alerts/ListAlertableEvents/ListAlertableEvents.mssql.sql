/* The two halves of the alertable events (EventEntity), merged in (created_at_utc, execution_number, event_id) order.
   Each seeks its own filtered index and drops unprofiled definitions before the merge, and only the returned page
   probes jobs. */
WITH failures AS (
    SELECT TOP (@p_alert_batch_size)
        e.event_id,
        e.created_at_utc,
        e.entity_id,
        e.event_code,
        e.execution_number,
        e.event_message,
        e.details_format_id,
        e.details,
        jd.definition_name,
        jd.alert_profile_code_effective,
        jd.alert_channel_name_effective
    FROM {{schema}}.events e WITH (FORCESEEK (ix_events_alertable_failures (namespace_id, created_at_utc)))
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = e.definition_id
    WHERE
        e.namespace_id = @p_namespace_id
        AND jd.alert_profile_code_effective <> 10 /* AlertProfile.None */
        /* Cursored by (created_at_utc, execution_number, event_id), never by id alone: the stamp is set inside the
           writing transaction and the id at insert, so a slow writer commits a low stamp under a high id and an id
           cursor would step over its neighbour for good. */
        /* Every alertable row is visible once its stamp is behind the horizon. */
        AND e.created_at_utc <= @p_horizon_utc
        AND e.created_at_utc >= @p_cursor_utc
        AND (
            e.created_at_utc > @p_cursor_utc
            OR e.execution_number > @p_cursor_execution_number
            OR (e.execution_number = @p_cursor_execution_number AND e.event_id > @p_cursor_event_id)
        )
        AND e.entity_code = 4 /* EntityKind.Job */
        AND e.event_code IN (9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */)
    ORDER BY e.created_at_utc, e.execution_number, e.event_id
),
successes AS (
    SELECT TOP (@p_alert_batch_size)
        e.event_id,
        e.created_at_utc,
        e.entity_id,
        e.event_code,
        e.execution_number,
        e.event_message,
        e.details_format_id,
        e.details,
        jd.definition_name,
        jd.alert_profile_code_effective,
        jd.alert_channel_name_effective
    FROM {{schema}}.events e WITH (FORCESEEK (ix_events_alertable_successes (namespace_id, created_at_utc)))
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = e.definition_id
    WHERE
        e.namespace_id = @p_namespace_id
        AND jd.alert_profile_code_effective <> 10 /* AlertProfile.None */
        AND e.created_at_utc <= @p_horizon_utc
        AND e.created_at_utc >= @p_cursor_utc
        AND (
            e.created_at_utc > @p_cursor_utc
            OR e.execution_number > @p_cursor_execution_number
            OR (e.execution_number = @p_cursor_execution_number AND e.event_id > @p_cursor_event_id)
        )
        -- A success resolves only its own job's failures, and a first attempt follows none, so only a retry's success is
        -- indexed as alertable or read here; at Audit every first-attempt success stays out of the index and the
        -- projector's path.
        AND e.entity_code = 4 /* EntityKind.Job */
        AND e.event_code = 11 /* EventCode.JobExecutionSucceeded */
        AND e.execution_number > 1
    ORDER BY e.created_at_utc, e.execution_number, e.event_id
)
SELECT
    p.event_id,
    p.created_at_utc,
    p.entity_id AS job_id,
    j.job_ref,
    p.definition_name AS job_name,
    p.alert_profile_code_effective AS alert_profile,
    p.alert_channel_name_effective AS alert_channel_name,
    p.event_code,
    p.execution_number,
    p.event_message,
    p.details_format_id,
    p.details,
    CAST(0 AS BIT) AS superseded
FROM (
    SELECT TOP (@p_alert_batch_size) *
    FROM (
        SELECT * FROM failures
        UNION ALL
        SELECT * FROM successes
    ) u
    ORDER BY u.created_at_utc, u.execution_number, u.event_id
) p
LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = p.entity_id
ORDER BY p.created_at_utc, p.execution_number, p.event_id;
