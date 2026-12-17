/* The plan was made from a snapshot: every version it read is fenced here, and a moved one, or a schedule naming
   the family that the plan never read, rejects the whole publication. A row with no retime details is one the
   plan only checks. */
/* The schedule lock of every namespace the plan touches, exclusive, in namespace id order, before any row lock,
   as docs/sql-internals.md "Schedule lock" says: a shared calendar's schedules span namespaces. */
/* One batch, one owned transaction; only the final SELECT selects a column. */
SELECT
FROM unnest(ARRAY(
    SELECT @p_namespace_id
    UNION
    SELECT s.namespace_id
    FROM {{schema}}.schedules s
    WHERE s.schedule_id IN (SELECT r.schedule_id FROM json_to_recordset(@p_rows::json) AS r (schedule_id INT4))
    ORDER BY 1
)) AS x (namespace_id), pg_advisory_xact_lock({{schedules_lock_key}}, x.namespace_id) AS publish_calendar_lock;

SELECT
FROM unnest(ARRAY(
    SELECT r.schedule_id FROM json_to_recordset(@p_rows::json) AS r (schedule_id INT4) ORDER BY r.schedule_id
)) AS k (schedule_id)
CROSS JOIN LATERAL (
    SELECT st.schedule_id
    FROM {{schema}}.schedules_state st
    WHERE st.schedule_id = k.schedule_id
    FOR UPDATE OF st
) publish_calendar_lock;

/* The candidate must still be the draft the plan saw, and the family's current version the one the caller
   expects. */
/* The calendar rows are read here, before the batch writes them. */
SELECT
FROM set_config('acta.publish_calendar_target', (
    SELECT
        json_build_array(json_build_object(
            'candidate_id', t.candidate_id,
            'current_id', t.current_id,
            'current_version', t.current_version,
            'valid',
            t.candidate_id IS NOT NULL
            AND COALESCE(t.current_version, 0) = @p_expected_current_version
            AND NOT EXISTS (
                SELECT 1
                FROM json_to_recordset(@p_rows::json) AS r (schedule_id INT4, expected_version BIGINT, expected_state_version BIGINT)
                LEFT JOIN {{schema}}.schedules s ON s.schedule_id = r.schedule_id
                LEFT JOIN {{schema}}.schedules_state st ON st.schedule_id = r.schedule_id
                WHERE s.version IS DISTINCT FROM r.expected_version OR st.version IS DISTINCT FROM r.expected_state_version)
            AND NOT EXISTS (
                SELECT 1
                FROM {{schema}}.schedules s
                INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
                WHERE
                    (s.namespace_id = @p_namespace_id OR @p_namespace_id = 1 /* NameSyntax.SystemNamespaceId */)
                    AND (
                        (s.expression_kind_code = 30 /* ScheduleExpressionKind.Calendar */ AND s.expression = @p_calendar_name)
                        OR s.availability_calendar_name = @p_calendar_name
                    )
                    AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
                    AND s.schedule_id NOT IN (SELECT r.schedule_id FROM json_to_recordset(@p_rows::json) AS r (schedule_id INT4)))
        ))::TEXT
    FROM (
        SELECT
            (SELECT c.calendar_id FROM {{schema}}.calendars c
             WHERE c.namespace_id = @p_namespace_id AND c.calendar_name = @p_calendar_name AND c.version = @p_candidate_version
               AND c.calendar_status_code = 10 /* CalendarStatus.Draft */) AS candidate_id,
            (SELECT c.calendar_id FROM {{schema}}.calendars c
             WHERE c.namespace_id = @p_namespace_id AND c.calendar_name = @p_calendar_name
               AND c.calendar_status_code = 20 /* CalendarStatus.Published */) AS current_id,
            (SELECT c.version FROM {{schema}}.calendars c
             WHERE c.namespace_id = @p_namespace_id AND c.calendar_name = @p_calendar_name
               AND c.calendar_status_code = 20 /* CalendarStatus.Published */) AS current_version
    ) t
), true);

UPDATE {{schema}}.calendars c
SET calendar_status_code = 150 /* CalendarStatus.Superseded */, modified_at_utc = now()
FROM json_to_recordset(current_setting('acta.publish_calendar_target')::json) AS t (current_id INT4, valid BOOLEAN)
WHERE c.calendar_id = t.current_id AND t.valid;

UPDATE {{schema}}.calendars c
SET calendar_status_code = 20 /* CalendarStatus.Published */, published_at_utc = now(), modified_at_utc = now()
FROM json_to_recordset(current_setting('acta.publish_calendar_target')::json) AS t (candidate_id INT4, valid BOOLEAN)
WHERE c.calendar_id = t.candidate_id AND t.valid;

-- The retime events are written before the cursor moves, as registration does, from the rows the plan carries.
INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    execution_number,
    details_format_id, details
)
SELECT
    e.event_code, now(), s.namespace_id,
    CASE WHEN s.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
    COALESCE(s.job_id, s.definition_id),
    s.definition_id, COALESCE(j.tenant_id, s.tenant_id), COALESCE(j.lineage_root_job_id, j.job_id),
    jr.execution_number,
    1 /* JobPayloadFormat.Json */, convert_to(e.details, 'UTF8')
FROM json_to_recordset(@p_rows::json) AS r (schedule_id INT4, retimed_details TEXT, skipped_details TEXT)
INNER JOIN {{schema}}.schedules s ON s.schedule_id = r.schedule_id
INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
LEFT JOIN {{schema}}.jobs j ON j.job_id = s.job_id
LEFT JOIN {{schema}}.jobs_state jr ON jr.job_id = s.job_id
CROSS JOIN LATERAL (
    SELECT 41 /* EventCode.ScheduleSkipped */ AS event_code, r.skipped_details AS details, 1 AS ord
    UNION ALL
    SELECT 40 /* EventCode.ScheduleRetimed */, r.retimed_details, 2
) e
CROSS JOIN json_to_recordset(current_setting('acta.publish_calendar_target')::json) AS t (valid BOOLEAN)
WHERE
    e.details IS NOT NULL
    AND t.valid
    AND COALESCE(j.event_recording_code, d.event_recording_code_effective) = 20 /* EventRecording.Audit */
ORDER BY r.schedule_id, e.ord;

UPDATE {{schema}}.schedules s
SET
    modified_at_utc = now(),
    version = s.version + 1
FROM json_to_recordset(@p_rows::json) AS r (schedule_id INT4, retimed_details TEXT)
CROSS JOIN json_to_recordset(current_setting('acta.publish_calendar_target')::json) AS t (valid BOOLEAN)
WHERE s.schedule_id = r.schedule_id AND r.retimed_details IS NOT NULL AND t.valid;

-- A paused schedule stays paused and wakes at its pause's end. An orphaned one carries no retime and is not written.
UPDATE {{schema}}.schedules_state st
SET
    next_occurrence_at_utc = r.next_occurrence_at_utc,
    next_evaluation_at_utc = CASE
        WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc
        ELSE r.next_occurrence_at_utc END,
    evaluation_status_code = CASE WHEN r.next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
    version = st.version + 1,
    modified_at_utc = now()
FROM json_to_recordset(@p_rows::json) AS r (schedule_id INT4, next_occurrence_at_utc TIMESTAMPTZ, retimed_details TEXT)
INNER JOIN {{schema}}.schedules s ON s.schedule_id = r.schedule_id
CROSS JOIN json_to_recordset(current_setting('acta.publish_calendar_target')::json) AS t (valid BOOLEAN)
WHERE st.schedule_id = r.schedule_id AND r.retimed_details IS NOT NULL AND t.valid;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    event_message, actor, details_format_id, details
)
SELECT
    5 /* EventCode.CalendarPublished */, now(), @p_namespace_id,
    2 /* EntityKind.Calendar */, t.candidate_id,
    @p_event_message, @p_actor, @p_details_format_id, @p_details
FROM json_to_recordset(current_setting('acta.publish_calendar_target')::json) AS t (candidate_id INT4, valid BOOLEAN)
WHERE t.valid;

SELECT
    CASE
        WHEN t.valid THEN 1 /* ControlAction.Applied */
        WHEN t.candidate_id IS NULL THEN 2 /* ControlAction.NotFound */
        ELSE 3 /* ControlAction.Rejected */
    END::SMALLINT AS action,
    t.current_version
FROM json_to_recordset(current_setting('acta.publish_calendar_target')::json)
    AS t (candidate_id INT4, current_version INT4, valid BOOLEAN);
