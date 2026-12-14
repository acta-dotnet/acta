SELECT
    j.job_id,
    j.job_ref,
    ns.namespace_name,
    d.definition_name,
    {{decode:job-kind:j.job_kind_code}} AS job_kind,
    j.job_kind_code,
    {{decode:job-status:r.job_status_code}} AS job_status,
    r.job_status_code,
    j.idempotency_key,
    j.correlation_key,
    j.concurrency_key,
    lane.lane_name,
    r.lane_position,
    j.parent_job_id,
    COALESCE(j.lineage_root_job_id, j.job_id) AS lineage_root_job_id,
    root.job_ref AS lineage_root_job_ref,
    j.tenant_id,
    t.tenant_name,
    j.schedule_id,
    {{decode:job-priority:r.job_priority_code}} AS job_priority,
    r.job_priority_code,
    CASE j.input_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', j.input_format_id)
    END AS input_format,
    -- The bytes are read as UTF-8: they take the type and collation of the typed NULL, where a CAST reads them in the
    -- database's code page before any collation applies.
    CASE
        WHEN
            j.input_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, j.input)
    END AS input_text,
    {{decode:event-recording:j.event_recording_code}} AS event_recording,
    j.event_recording_code,
    CASE r.result_format_id
        WHEN 0 /* JobPayloadFormat.None */ THEN 'none'
        WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
        WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
        ELSE CONCAT('custom-', r.result_format_id)
    END AS result_format,
    CASE
        WHEN
            r.result_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, r.result)
    END AS result_text,
    r.next_run_at_utc,
    r.execution_number,
    r.failure_count,
    r.leased_by_worker_id,
    w.host_name AS leased_by_worker_host_name,
    r.lease_expires_at_utc,
    r.retention_until_utc,
    j.created_at_utc,
    r.modified_at_utc,
    r.version
FROM {{schema}}.jobs AS j
JOIN {{schema}}.jobs_state AS r ON r.job_id = j.job_id
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions AS d ON d.definition_id = j.definition_id
LEFT JOIN {{schema}}.jobs AS root ON root.job_id = COALESCE(j.lineage_root_job_id, j.job_id)
LEFT JOIN {{schema}}.tenants AS t ON t.tenant_id = j.tenant_id
LEFT JOIN {{schema}}.workers AS w ON w.worker_id = r.leased_by_worker_id
LEFT JOIN {{schema}}.lanes AS lane WITH (FORCESEEK, NOLOCK) ON lane.lane_id = r.lane_id
