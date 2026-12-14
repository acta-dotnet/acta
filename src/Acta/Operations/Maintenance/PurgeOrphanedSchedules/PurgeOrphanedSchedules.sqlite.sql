-- SQLite owns one immediate transaction for the file.
DROP TABLE IF EXISTS temp._purge_schedules;

CREATE TEMP TABLE _purge_schedules AS
SELECT s.schedule_id
FROM {{schema}}.schedules s
INNER JOIN {{schema}}.schedules_state st ON st.schedule_id = s.schedule_id
INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
WHERE
    s.namespace_id = @p_namespace_id
    AND s.job_id IS NULL
    AND (
        s.schedule_status_code = 240 /* ScheduleStatusCode.Orphaned */
        OR d.definition_status_code = 240 /* DefinitionStatusCode.Retired */
    )
    AND st.outstanding_count = 0
    AND s.modified_at_utc < @p_cutoff_utc
    AND st.modified_at_utc < @p_cutoff_utc
ORDER BY s.schedule_id
LIMIT @p_batch_size;

INSERT INTO {{schema}}.events (
    event_code, created_at_utc, namespace_id,
    entity_code, entity_id,
    definition_id, tenant_id, lineage_root_job_id,
    event_message, details_format_id, details
)
SELECT
    38 /* EventCode.ScheduleRemoved */, {{now}}, s.namespace_id,
    3 /* EntityCode.Definition */, s.definition_id,
    s.definition_id, s.tenant_id, NULL,
    'Purged by retention after the schedule was orphaned or its definition retired.',
    1 /* JobPayloadFormat.Json */,
    CAST('{"schedule":"' || s.schedule_name || '"}' AS BLOB)
FROM temp._purge_schedules k
INNER JOIN {{schema}}.schedules s ON s.schedule_id = k.schedule_id;

DELETE FROM {{schema}}.schedules_state WHERE schedule_id IN (SELECT k.schedule_id FROM temp._purge_schedules k);
DELETE FROM {{schema}}.schedules WHERE schedule_id IN (SELECT k.schedule_id FROM temp._purge_schedules k);

SELECT COUNT(*) AS deleted_count FROM temp._purge_schedules;
