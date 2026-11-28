/* The page is the next rows in (created_at_utc, execution_number, event_id) order, which no index holds: this finds the
   stamp the page ends at in index order, and the next statement reads up to it, its whole group and no further. Both
   read only profiled definitions' events, which a purge keeps until projected, so no row vanishes between them. */
DECLARE @page_last_utc DATETIME2(7) = ( -- the parameters' type, not the column's: the next read's bounds form one seek range
    SELECT MAX(p.created_at_utc)
    FROM (
        SELECT TOP (@p_alert_batch_size) e.created_at_utc
        FROM {{schema}}.events e WITH (FORCESEEK (ix_events_namespace_created (namespace_id, created_at_utc)))
        INNER JOIN {{schema}}.definitions jd ON jd.definition_id = e.definition_id
        WHERE
            e.namespace_id = @p_namespace_id
            AND jd.alert_profile_code_effective <> 10 /* AlertProfileCode.None */
            /* Cursored by (created_at_utc, execution_number, event_id), never by id alone: the stamp is set inside the
               writing transaction and the id at insert, so a slow writer commits a low stamp under a high id and an id
               cursor would step over its neighbour for good. Every alertable row is visible once its stamp is behind the horizon. */
            AND e.created_at_utc <= @p_horizon_utc
            AND e.created_at_utc >= @p_cursor_utc
            AND (
                e.created_at_utc > @p_cursor_utc
                OR e.execution_number > @p_cursor_execution_number
                OR (e.execution_number = @p_cursor_execution_number AND e.event_id > @p_cursor_event_id)
            )
            AND e.entity_code = 4 /* EntityCode.Job */
            AND e.event_code IN (
                11 /* EventCode.JobExecutionSucceeded */, 9 /* EventCode.JobExecutionFailed */,
                10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */
            )
            /* A success resolves only its own job's failures, and a first attempt follows none, so only a retry's
               success is read; at Audit every other success would cost the projector a resolve that closes nothing. */
            AND (e.event_code <> 11 /* EventCode.JobExecutionSucceeded */ OR e.execution_number > 1)
        ORDER BY e.created_at_utc, e.event_id
    ) p
);

/* The seek keeps the read to the cursor's stamp through @page_last_utc whatever the estimates, and RECOMPILE plans it
   for the stamp found rather than a guess at a local variable. */
SELECT TOP (@p_alert_batch_size)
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
    CAST(0 AS BIT) AS superseded
FROM {{schema}}.events e WITH (FORCESEEK (ix_events_namespace_created (namespace_id, created_at_utc)))
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = e.definition_id
LEFT JOIN {{schema}}.jobs j WITH (FORCESEEK) ON j.job_id = e.entity_id
WHERE
    e.namespace_id = @p_namespace_id
    AND jd.alert_profile_code_effective <> 10 /* AlertProfileCode.None */
    AND e.created_at_utc <= @page_last_utc
    AND e.created_at_utc >= @p_cursor_utc
    AND (
        e.created_at_utc > @p_cursor_utc
        OR e.execution_number > @p_cursor_execution_number
        OR (e.execution_number = @p_cursor_execution_number AND e.event_id > @p_cursor_event_id)
    )
    AND e.entity_code = 4 /* EntityCode.Job */
    AND e.event_code IN (
        11 /* EventCode.JobExecutionSucceeded */, 9 /* EventCode.JobExecutionFailed */,
        10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */
    )
    AND (e.event_code <> 11 /* EventCode.JobExecutionSucceeded */ OR e.execution_number > 1)
ORDER BY e.created_at_utc, e.execution_number, e.event_id
OPTION (RECOMPILE);
