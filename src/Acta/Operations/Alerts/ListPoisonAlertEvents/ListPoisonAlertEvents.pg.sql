/* Each skip names its job, so the event is sought through ix_events_entity_timeline rather than by id, which no index
   leads with. A newer success of the same job supersedes the skipped event: the incident it would open has closed. */
SELECT
    e.event_id,
    e.created_at_utc,
    e.entity_id AS job_id,
    j.job_ref,
    jd.definition_name AS job_name,
    jd.alert_profile_code_effective AS alert_profile,
    jd.alert_channel_name_effective AS alert_channel_name,
    e.event_code,
    e.event_message,
    e.details_format_id,
    e.details,
    EXISTS (
        SELECT 1
        FROM {{schema}}.events s
        WHERE
            s.entity_code = 4 /* EntityCode.Job */
            AND s.entity_id = e.entity_id
            AND s.event_code = 11 /* EventCode.JobExecutionSucceeded */
            AND (s.created_at_utc > e.created_at_utc OR (s.created_at_utc = e.created_at_utc AND s.event_id > e.event_id))
    ) AS superseded
FROM jsonb_to_recordset(@p_alert_poison_events::jsonb) AS p (event_id BIGINT, job_id BIGINT)
INNER JOIN {{schema}}.events e
    ON
        e.entity_code = 4 /* EntityCode.Job */
        AND e.entity_id = p.job_id
        AND e.event_id = p.event_id
INNER JOIN {{schema}}.definitions jd ON jd.definition_id = e.definition_id
LEFT JOIN {{schema}}.jobs j ON j.job_id = e.entity_id
WHERE
    e.namespace_id = @p_namespace_id
    AND e.event_code IN (
        11 /* EventCode.JobExecutionSucceeded */, 9 /* EventCode.JobExecutionFailed */,
        10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */
    )
ORDER BY e.created_at_utc, e.event_id;
