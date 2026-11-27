-- A row another transaction holds drops out of the page and the count, as an uncommitted row does under read-committed
-- snapshot, so the listing never waits on an application's open enqueue.
DECLARE @ns_id INT = NULL;

IF @p_namespace_name IS NOT NULL
    BEGIN
        SELECT @ns_id = namespace_id
        FROM {{schema}}.namespaces
        WHERE namespace_name = @p_namespace_name;
    END;

SELECT TOP (@p_take)
    j.job_id,
    ns.namespace_name AS job_namespace,
    jd.definition_name AS job_name,
    j.parent_job_id,
    j.lineage_root_job_id,
    j.idempotency_key,
    j.correlation_key,
    r.job_status_code AS status,
    r.job_priority_code AS priority,
    j.created_at_utc,
    r.modified_at_utc,
    r.next_run_at_utc,
    r.execution_number,
    r.failure_count,
    j.job_ref,
    pjob.job_ref AS parent_job_ref,
    rjob.job_ref AS lineage_root_job_ref,
    j.tenant_id,
    t.tenant_name,
    lane.lane_name AS lane
FROM {{schema}}.jobs j WITH (READCOMMITTEDLOCK, READPAST)
JOIN {{schema}}.jobs_state r WITH (READCOMMITTEDLOCK, READPAST) ON r.job_id = j.job_id
JOIN {{schema}}.namespaces ns ON ns.namespace_id = j.namespace_id
JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
LEFT JOIN {{schema}}.jobs pjob ON pjob.job_id = j.parent_job_id
LEFT JOIN {{schema}}.jobs rjob ON rjob.job_id = j.lineage_root_job_id
LEFT JOIN {{schema}}.tenants t ON t.tenant_id = j.tenant_id
LEFT JOIN {{schema}}.lanes lane WITH (FORCESEEK, NOLOCK) ON lane.lane_id = r.lane_id
WHERE
    (@p_namespace_name IS NULL OR j.namespace_id = @ns_id)
    AND (@p_job_status_code IS NULL OR r.job_status_code = @p_job_status_code)
    AND (@p_job_name IS NULL OR jd.definition_name = @p_job_name)
    AND (@p_parent_job_id IS NULL OR j.parent_job_id = @p_parent_job_id)
    AND (@p_tenant_id IS NULL OR j.tenant_id = @p_tenant_id)
    AND (@p_tenant_name IS NULL OR t.tenant_name = @p_tenant_name)
    AND (@p_correlation_key IS NULL OR j.correlation_key = @p_correlation_key)
    AND (@p_tag_filters IS NULL OR NOT EXISTS (
        SELECT 1
        FROM
            OPENJSON (@p_tag_filters)
            WITH (tag_name VARCHAR(128) '$.tag_name', tag_value_search NVARCHAR(128) '$.tag_value_search') f
        WHERE NOT EXISTS (
            SELECT 1
            FROM {{schema}}.tags t
            WHERE
                t.entity_code = 4 /* EntityCode.Job */ AND t.entity_id = j.job_id
                AND t.tag_name = f.tag_name
                AND (f.tag_value_search IS NULL OR t.tag_value_search = f.tag_value_search)
        )
    ))
    -- A branch per value, so OPTION (RECOMPILE) reduces a bound value to a plain IN or NOT IN.
    AND (
        @p_finished IS NULL
        OR (@p_finished = 1 AND r.job_status_code IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */))
        OR (@p_finished = 0 AND r.job_status_code NOT IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */))
    )
    AND (@p_lane_filter IS NULL OR r.lane_id IN (SELECT l.lane_id FROM {{schema}}.lanes l WITH (INDEX (ux_lanes_namespace_name), READCOMMITTEDLOCK, READPAST, ROWLOCK) WHERE l.lane_name = @p_lane_filter))
    AND (@p_job_kind_code IS NULL OR j.job_kind_code = @p_job_kind_code)
    AND (
        @p_cursor_created_at_utc IS NULL
        OR j.created_at_utc < @p_cursor_created_at_utc
        OR (j.created_at_utc = @p_cursor_created_at_utc AND j.job_id < @p_cursor_id)
    )
ORDER BY j.created_at_utc DESC, j.job_id DESC
OPTION (RECOMPILE);

SELECT
    CASE WHEN @p_include_total IS NOT NULL THEN (
        SELECT COUNT(*)
        FROM {{schema}}.jobs j WITH (READCOMMITTEDLOCK, READPAST)
        JOIN {{schema}}.jobs_state r WITH (READCOMMITTEDLOCK, READPAST) ON r.job_id = j.job_id
        WHERE
            (@p_namespace_name IS NULL OR j.namespace_id = @ns_id)
            AND (@p_job_status_code IS NULL OR r.job_status_code = @p_job_status_code)
            AND (@p_job_name IS NULL OR EXISTS (
                SELECT 1
                FROM {{schema}}.definitions jd
                WHERE
                    jd.definition_id = j.definition_id
                    AND jd.definition_name = @p_job_name
            ))
            AND (@p_parent_job_id IS NULL OR j.parent_job_id = @p_parent_job_id)
            AND (@p_tenant_id IS NULL OR j.tenant_id = @p_tenant_id)
            AND (
                @p_tenant_name IS NULL
                OR j.tenant_id IN (SELECT tk.tenant_id FROM {{schema}}.tenants tk WHERE tk.tenant_name = @p_tenant_name)
            )
            AND (@p_correlation_key IS NULL OR j.correlation_key = @p_correlation_key)
            AND (@p_tag_filters IS NULL OR NOT EXISTS (
                SELECT 1
                FROM
                    OPENJSON (@p_tag_filters)
                    WITH (tag_name VARCHAR(128) '$.tag_name', tag_value_search NVARCHAR(128) '$.tag_value_search') f
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.tags t
                    WHERE
                        t.entity_code = 4 /* EntityCode.Job */ AND t.entity_id = j.job_id
                        AND t.tag_name = f.tag_name
                        AND (f.tag_value_search IS NULL OR t.tag_value_search = f.tag_value_search)
                )
            ))
            AND (
                @p_finished IS NULL
                OR (@p_finished = 1 AND r.job_status_code IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */))
                OR (@p_finished = 0 AND r.job_status_code NOT IN (100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */))
            )
            AND (@p_lane_filter IS NULL OR r.lane_id IN (SELECT l.lane_id FROM {{schema}}.lanes l WITH (INDEX (ux_lanes_namespace_name), READCOMMITTEDLOCK, READPAST, ROWLOCK) WHERE l.lane_name = @p_lane_filter))
            AND (@p_job_kind_code IS NULL OR j.job_kind_code = @p_job_kind_code)
    ) END
OPTION (RECOMPILE);
