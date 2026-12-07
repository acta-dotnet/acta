SELECT
    e.event_id,
    e.created_at_utc,
    ns.namespace_name,
    e.namespace_id,
    {{decode:entity:e.entity_code}} AS entity,
    e.entity_code,
    e.entity_id,
    {{decode:event:e.event_code}} AS event,
    e.event_code,
    e.definition_id,
    d.definition_name,
    e.tenant_id,
    t.tenant_name,
    COALESCE(e.lineage_root_job_id, CASE WHEN e.entity_code = 4 /* EntityCode.Job */ THEN e.entity_id END) AS lineage_root_job_id,
    root.job_ref AS lineage_root_job_ref,
    e.worker_id,
    wkr.worker_ref,
    e.execution_number,
    e.duration_ms,
    e.wait_ms,
    e.event_message,
    e.actor,
    CASE e.details_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', e.details_format_id)
    END AS details_format,
    CASE
        WHEN
            e.details_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, e.details)
    END AS details_text
FROM {{schema}}.events AS e
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = e.namespace_id
LEFT JOIN {{schema}}.definitions AS d ON d.definition_id = e.definition_id
LEFT JOIN {{schema}}.tenants AS t
    ON t.tenant_id = COALESCE(e.tenant_id, CASE WHEN e.entity_code = 6 /* EntityCode.Tenant */ THEN e.entity_id END)
LEFT JOIN {{schema}}.jobs AS root
    ON root.job_id = COALESCE(e.lineage_root_job_id, CASE WHEN e.entity_code = 4 /* EntityCode.Job */ THEN e.entity_id END)
LEFT JOIN {{schema}}.workers AS wkr ON wkr.worker_id = e.worker_id
