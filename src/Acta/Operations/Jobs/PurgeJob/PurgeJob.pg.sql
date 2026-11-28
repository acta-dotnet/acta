-- One batch, one transaction; only the final SELECT selects a column. The job's rows are locked first,
-- and every write waits on one decision.

-- A finished job may go; a permanent slot only with no firing outstanding and no live schedule pinning it, the
-- deliberate decommission of a slot whose schedules are all orphaned or whose definition is retired.
SELECT FROM set_config('acta.purge_job_row', COALESCE((SELECT json_agg(purge_job_lock)::TEXT FROM (
    SELECT
        r.job_status_code AS from_status, j.namespace_id, j.definition_id, j.tenant_id, j.lineage_root_job_id, j.parent_job_id,
        CASE
            WHEN j.job_kind_code <> 20 /* JobKindCode.Permanent */ THEN r.job_status_code IN (
                100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */
            )
            WHEN r.job_status_code NOT IN (40 /* JobStatusCode.Idle */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */)
                THEN false
            WHEN EXISTS (
                SELECT 1
                FROM {{schema}}.checkpoints cp
                WHERE cp.job_id = j.job_id AND cp.checkpoint_kind_code = 60 /* CheckpointKindCode.Firing */
                    AND cp.checkpoint_name = 'sys.firing' AND cp.checkpoint_status_code = 10 /* CheckpointStatusCode.Pending */
            ) THEN false
            WHEN EXISTS (
                SELECT 1
                FROM {{schema}}.schedules sc
                JOIN {{schema}}.definitions d ON d.definition_id = sc.definition_id
                WHERE sc.job_id = j.job_id AND sc.schedule_status_code <> 240 /* ScheduleStatusCode.Orphaned */
                    AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
            ) THEN false
            ELSE true
        END AS eligible
    FROM {{schema}}.jobs j
    JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
    WHERE j.job_id = @p_job_id
    FOR UPDATE OF j, r
) purge_job_lock), '[]'), true);

/* parent_job_id carries no FK, so a job with children is kept (their lineage would dangle), and so is a finished child of a
   live parent: the parent's replay dedupes onto it and reads its result. So is a job the alert projector still owes an
   event, whose raise reads the job row: an event it reads, of an alert-enabled definition, past the floor. */
SELECT FROM set_config('acta.purge_job_action', (
    SELECT
        CASE
            WHEN s.from_status IS NULL THEN 2 /* ControlAction.NotFound */
            WHEN NOT s.eligible THEN 3 /* ControlAction.Rejected */
            WHEN EXISTS (SELECT 1 FROM {{schema}}.jobs c WHERE c.parent_job_id = @p_job_id) THEN 3 /* ControlAction.Rejected */
            WHEN EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state p
                WHERE
                    p.job_id = s.parent_job_id
                    AND p.job_status_code NOT IN (
                        100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */
                    )
            ) THEN 3 /* ControlAction.Rejected */
            WHEN EXISTS (
                SELECT 1
                FROM {{schema}}.events e
                JOIN {{schema}}.definitions d ON d.definition_id = e.definition_id
                WHERE
                    e.entity_code = 4 /* EntityCode.Job */
                    AND e.entity_id = @p_job_id
                    AND e.created_at_utc >= @p_alert_floor_utc
                    AND (
                        e.created_at_utc > @p_alert_floor_utc
                        OR e.execution_number > @p_alert_floor_execution_number
                        OR (e.execution_number = @p_alert_floor_execution_number AND e.event_id > @p_alert_floor_event_id)
                    )
                    AND (
                        e.event_code IN (
                            9 /* EventCode.JobExecutionFailed */, 10 /* EventCode.JobExecutionOrphaned */, 13 /* EventCode.JobFailed */
                        )
                        OR (e.event_code = 11 /* EventCode.JobExecutionSucceeded */ AND e.execution_number > 1)
                    )
                    AND d.alert_profile_code_effective <> 10 /* AlertProfileCode.None */
            ) THEN 3 /* ControlAction.Rejected */
            ELSE 1 /* ControlAction.Applied */
        END::TEXT
    FROM (SELECT 1) one
    LEFT JOIN json_to_recordset(current_setting('acta.purge_job_row')::json) AS s (
        from_status SMALLINT, parent_job_id BIGINT, eligible BOOLEAN
    ) ON true
), true);

DELETE FROM {{schema}}.tags
WHERE
    entity_code = 4 /* EntityCode.Job */
    AND entity_id = @p_job_id
    AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;

DELETE FROM {{schema}}.events
WHERE
    entity_code = 4 /* EntityCode.Job */
    AND entity_id = @p_job_id
    AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;
DELETE FROM {{schema}}.alerts
WHERE job_id = @p_job_id AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;
DELETE FROM {{schema}}.checkpoints
WHERE job_id = @p_job_id AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;
DELETE FROM {{schema}}.steps
WHERE job_id = @p_job_id AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;
DELETE FROM {{schema}}.schedules_state
WHERE
    schedule_id IN (SELECT s.schedule_id FROM {{schema}}.schedules s WHERE s.job_id = @p_job_id)
    AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;
DELETE FROM {{schema}}.schedules
WHERE job_id = @p_job_id AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;
DELETE FROM {{schema}}.jobs
WHERE job_id = @p_job_id AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;
DELETE FROM {{schema}}.jobs_state
WHERE job_id = @p_job_id AND current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;

-- The tombstone keeps the deleted job's id as its subject; its details snapshot what no surviving event carries.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id, entity_code, entity_id, definition_id, tenant_id, lineage_root_job_id,
    event_message, actor, details_format_id, details)
SELECT
    17 /* EventCode.JobPurged */, now(), s.namespace_id, 4 /* EntityCode.Job */, @p_job_id, s.definition_id, s.tenant_id,
    COALESCE(s.lineage_root_job_id, @p_job_id), @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.purge_job_row')::json) AS s (
    namespace_id INT4, definition_id INT4, tenant_id INT4, lineage_root_job_id BIGINT
)
WHERE current_setting('acta.purge_job_action')::SMALLINT = 1 /* ControlAction.Applied */;

SELECT
    a.action,
    CASE WHEN a.action = 3 /* ControlAction.Rejected */ THEN s.from_status END AS status
FROM (SELECT current_setting('acta.purge_job_action')::SMALLINT AS action) a
LEFT JOIN json_to_recordset(current_setting('acta.purge_job_row')::json) AS s (from_status SMALLINT) ON true;
