/* The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"): the
   state and config rows go together, and no deploy, admission, or completion settlement can race. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT FROM pg_advisory_xact_lock({{schedules_lock_key}}, @p_namespace_id) AS purge_orphaned_schedules_lock;

SELECT FROM set_config('acta.purge_orphaned_schedules_ids', ARRAY(
    SELECT s.schedule_id
    FROM {{schema}}.schedules s
    INNER JOIN {{schema}}.schedules_state st ON st.schedule_id = s.schedule_id
    INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
    WHERE
        s.namespace_id = @p_namespace_id
        AND s.job_id IS NULL
        AND (
            s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
            OR d.definition_status_code = 240 /* DefinitionStatus.Retired */
        )
        AND st.outstanding_count = 0
        AND s.modified_at_utc < @p_cutoff_utc
        AND st.modified_at_utc < @p_cutoff_utc
    ORDER BY s.schedule_id
    LIMIT @p_batch_size
)::TEXT, true);

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    event_message, details_format_id, details
)
SELECT
    38 /* EventCode.ScheduleRemoved */, now(), s.namespace_id,
    3 /* EntityKind.Definition */, s.definition_id,
    s.definition_id, s.tenant_id, NULL,
    'Purged by retention after the schedule was orphaned or its definition retired.',
    1 /* JobPayloadFormat.Json */,
    convert_to('{"schedule":"' || s.schedule_name || '"}', 'UTF8')
FROM {{schema}}.schedules s
WHERE s.schedule_id = ANY (current_setting('acta.purge_orphaned_schedules_ids')::INT4[]);

DELETE FROM {{schema}}.schedules_state st
WHERE st.schedule_id = ANY (current_setting('acta.purge_orphaned_schedules_ids')::INT4[]);

WITH deleted AS (
    DELETE FROM {{schema}}.schedules s
    WHERE s.schedule_id = ANY (current_setting('acta.purge_orphaned_schedules_ids')::INT4[])
    RETURNING 1
)
SELECT count(*)::INT4 AS deleted_count FROM deleted;
