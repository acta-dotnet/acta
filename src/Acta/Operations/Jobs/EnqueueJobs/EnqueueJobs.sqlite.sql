-- Single-pass batch guard: scans jsonb_each once and raises the highest-priority rejection across all rows.
WITH checked AS (
    SELECT
        CASE
            WHEN ns.namespace_id IS NULL OR jd.definition_id IS NULL THEN 1
            WHEN ns.namespace_status_code <> 10 /* NamespaceStatusCode.Active */ AND json_extract(r.value, '$.parent_job_id') IS NULL THEN 2
            WHEN jd.definition_status_code <> 10 /* DefinitionStatusCode.Active */ THEN 3
            WHEN @p_parent_execution_number IS NOT NULL AND json_extract(r.value, '$.parent_job_id') IS NULL THEN 4
            WHEN
                @p_parent_execution_number IS NOT NULL
                AND (
                    pr.job_id IS NULL
                    OR pr.job_status_code <> 50 /* JobStatusCode.Executing */
                    OR pr.execution_number <> @p_parent_execution_number
                    OR pr.leased_by_worker_id IS NOT @p_parent_worker_id
                )
                THEN 5
            WHEN
                @p_parent_execution_number IS NULL
                AND json_extract(r.value, '$.parent_job_id') IS NOT NULL
                AND (
                    pr.job_id IS NULL
                    OR pr.job_status_code IN (
                        100 /* JobStatusCode.Succeeded */, 200 /* JobStatusCode.Failed */, 220 /* JobStatusCode.Cancelled */
                    )
                )
                THEN 6
            WHEN json_extract(r.value, '$.tenant_name') IS NOT NULL AND t.tenant_id IS NULL THEN 7
            WHEN json_extract(r.value, '$.tenant_name') IS NOT NULL AND t.tenant_status_code <> 10 /* TenantStatusCode.Active */ THEN 8
            WHEN
                jd.tenant_requirement_code = 20 /* TenantRequirementCode.Required */
                AND json_extract(r.value, '$.tenant_name') IS NULL
                AND pj.tenant_id IS NULL
                THEN 9
            WHEN
                jd.tenant_requirement_code = 30 /* TenantRequirementCode.Forbidden */
                AND json_extract(r.value, '$.tenant_name') IS NOT NULL
                THEN 10
            WHEN
                t.tenant_id IS NOT NULL
                AND pj.job_id IS NOT NULL
                AND json_extract(r.value, '$.tenant_override') = 0
                AND pj.tenant_id IS NOT NULL
                AND pj.tenant_id <> t.tenant_id
                THEN 11
            WHEN
                t.tenant_id IS NOT NULL
                AND json_extract(r.value, '$.parent_job_id') IS NULL
                AND json_extract(r.value, '$.idempotency_key') IS NOT NULL
                AND EXISTS (
                    SELECT 1 FROM {{schema}}.jobs j
                    WHERE
                        j.namespace_id = ns.namespace_id
                        AND j.idempotency_key = json_extract(r.value, '$.idempotency_key')
                        AND j.parent_job_id IS NULL
                        AND j.tenant_id <> t.tenant_id
                )
                THEN 12
        END AS err_rank
    FROM jsonb_each(@p_rows) r
    LEFT JOIN {{schema}}.namespaces ns ON ns.namespace_name = json_extract(r.value, '$.namespace_name')
    LEFT JOIN {{schema}}.definitions jd
        ON jd.namespace_id = ns.namespace_id AND jd.definition_name = json_extract(r.value, '$.job_name')
    LEFT JOIN {{schema}}.tenants t
        ON json_extract(r.value, '$.tenant_name') IS NOT NULL AND t.tenant_name = json_extract(r.value, '$.tenant_name')
    LEFT JOIN {{schema}}.jobs pj
        ON json_extract(r.value, '$.parent_job_id') IS NOT NULL AND pj.job_id = json_extract(r.value, '$.parent_job_id')
    LEFT JOIN {{schema}}.jobs_state pr ON pr.job_id = pj.job_id
)
SELECT
    ACTA_ERROR(
        CASE MIN(err_rank)
            WHEN 1
                THEN 'ACTA:ENQ_ROUTE_UNKNOWN:Enqueue rejected: one or more rows reference an unknown'
                    || ' namespace or job. Have the jobs been deployed there (jobs deploy)?'
            WHEN 2 THEN 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.'
            WHEN 3 THEN 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.'
            WHEN 4
                THEN 'Enqueue rejected: a fenced enqueue_jobs batch must carry one non-null parent_job_id across all rows.'
            WHEN 5 THEN 'ACTA:EXECUTION_FENCED:enqueue_jobs: the parent job is no longer executing this attempt.'
            WHEN 6 THEN 'ACTA:ENQ_PARENT_UNAVAILABLE:Enqueue rejected: one or more child rows reference a missing or terminal parent job.'
            WHEN 7 THEN 'ACTA:ENQ_TENANT_UNKNOWN:Enqueue rejected: one or more rows reference an unknown tenant.'
            WHEN 8 THEN 'ACTA:ENQ_TENANT_SUSPENDED:Enqueue rejected: one or more rows reference a suspended tenant.'
            WHEN 9
                THEN 'ACTA:ENQ_TENANT_REQUIRED:Enqueue rejected: one or more rows target a definition that requires a tenant and carry none.'
            WHEN 10
                THEN 'ACTA:ENQ_TENANT_FORBIDDEN:Enqueue rejected: one or more rows target a definition that forbids a tenant and name one.'
            WHEN 11
                THEN 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: one or more child rows name a TenantName'
                    || ' that differs from the parent tenant without an explicit override.'
            WHEN 12
                THEN 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: one or more rows name an idempotency key'
                    || ' another tenant''s job holds.'
        END
    )
FROM checked
HAVING MIN(err_rank) IS NOT NULL;

-- begin child-only
-- A fenced child batch must name exactly one parent across all rows (null parents and the fence itself are
-- already checked in the single-pass guard above before any tenant check runs).
SELECT ACTA_ERROR('Enqueue rejected: a fenced enqueue_jobs batch must carry one non-null parent_job_id across all rows.')
WHERE
    @p_parent_execution_number IS NOT NULL
    AND (
        NOT EXISTS (SELECT 1 FROM jsonb_each(@p_rows) r)
        OR (SELECT COUNT(DISTINCT json_extract(r.value, '$.parent_job_id')) FROM jsonb_each(@p_rows) r) <> 1
    );

-- Checked before lanes are inserted so a rejected batch leaves no rows behind even in a caller transaction.
SELECT
    ACTA_ERROR(
        'ACTA:ENQ_ANCESTOR_LANE:Enqueue rejected: one or more child rows name the lane of an unfinished'
        || ' ancestor, so they would wait behind the ancestor that waits for them.'
    )
WHERE EXISTS (
    WITH RECURSIVE ancestors (lane_id, job_id, parent_job_id) AS (
        SELECT l.lane_id, a.job_id, a.parent_job_id
        FROM jsonb_each(@p_rows) r
        JOIN {{schema}}.namespaces ns ON ns.namespace_name = json_extract(r.value, '$.namespace_name')
        JOIN {{schema}}.definitions jd ON jd.namespace_id = ns.namespace_id AND jd.definition_name = json_extract(r.value, '$.job_name')
        JOIN {{schema}}.lanes l
            ON
                l.namespace_id = ns.namespace_id
                AND l.lane_name = COALESCE(json_extract(r.value, '$.lane_name'), jd.lane_name)
        JOIN {{schema}}.jobs a ON a.job_id = json_extract(r.value, '$.parent_job_id')
        UNION ALL
        SELECT c.lane_id, a.job_id, a.parent_job_id
        FROM {{schema}}.jobs a
        JOIN ancestors c ON a.job_id = c.parent_job_id
    )
    SELECT 1
    FROM ancestors c
    JOIN {{schema}}.jobs_state ar ON ar.job_id = c.job_id
    WHERE
        ar.lane_id = c.lane_id
        AND ar.job_status_code IN (
            10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
            30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
        )
);
-- end child-only

-- The immediate transaction is the lanes' mutex on SQLite: it serializes this batch against every
-- settle and enqueue, so Ready versus Blocked below is decided on a stable member set. The upsert hands
-- the batch one range of positions per lane, one for every row naming it.
INSERT INTO {{schema}}.lanes (namespace_id, lane_name, last_position)
SELECT ns.namespace_id, COALESCE(json_extract(r.value, '$.lane_name'), jd.lane_name), COUNT(*)
FROM jsonb_each(@p_rows) r
JOIN {{schema}}.namespaces ns ON ns.namespace_name = json_extract(r.value, '$.namespace_name')
JOIN {{schema}}.definitions jd ON jd.namespace_id = ns.namespace_id AND jd.definition_name = json_extract(r.value, '$.job_name')
WHERE COALESCE(json_extract(r.value, '$.lane_name'), jd.lane_name) IS NOT NULL
GROUP BY ns.namespace_id, COALESCE(json_extract(r.value, '$.lane_name'), jd.lane_name)
ON CONFLICT (namespace_id, lane_name) DO UPDATE SET last_position = last_position + excluded.last_position;

-- One ordered insert for roots and children alike, so job-id order equals the caller's batch order.
-- The untargeted DO NOTHING skips a row that repeats a idempotency key under either unique index.
INSERT INTO {{schema}}.jobs (
    job_kind_code, job_ref, lineage_root_job_id, parent_job_id, idempotency_key, correlation_key,
    namespace_id, definition_id, tenant_id,
    input_format_id, input, concurrency_key, event_recording_code
)
SELECT
    10 /* JobKindCode.Ordinary */,
    JSON_EXTRACT(r.value, '$.job_ref'),
    CASE WHEN pj.job_id IS NOT NULL THEN COALESCE(pj.lineage_root_job_id, pj.job_id) END,
    pj.job_id,
    JSON_EXTRACT(r.value, '$.idempotency_key'),
    COALESCE(JSON_EXTRACT(r.value, '$.correlation_key'), pj.correlation_key),
    ns.namespace_id,
    jd.definition_id,
    CASE
        WHEN jd.tenant_requirement_code = 30 /* TenantRequirementCode.Forbidden */ THEN NULL
        ELSE COALESCE(
            (
                SELECT t.tenant_id FROM {{schema}}.tenants t
                WHERE t.tenant_name = JSON_EXTRACT(r.value, '$.tenant_name') AND t.tenant_status_code = 10 /* TenantStatusCode.Active */
            ),
            pj.tenant_id
        )
    END,
    JSON_EXTRACT(r.value, '$.input_format_id'),
    CASE
        WHEN JSON_EXTRACT(r.value, '$.input_format_id') <> 0 /* JobPayloadFormat.None */
            THEN COALESCE(SUBSTR(@p_inputs, JSON_EXTRACT(r.value, '$.input_at'), JSON_EXTRACT(r.value, '$.input_length')), X'')
    END,
    JSON_EXTRACT(r.value, '$.concurrency_key'),
    jd.event_recording_code_effective
FROM jsonb_each(@p_rows) r
JOIN {{schema}}.namespaces ns ON ns.namespace_name = json_extract(r.value, '$.namespace_name')
JOIN {{schema}}.definitions jd ON jd.namespace_id = ns.namespace_id AND jd.definition_name = json_extract(r.value, '$.job_name')
LEFT JOIN {{schema}}.jobs pj ON pj.job_id = json_extract(r.value, '$.parent_job_id')
WHERE
    json_extract(r.value, '$.parent_job_id') IS NULL
    OR pj.job_id IS NOT NULL
ORDER BY json_extract(r.value, '$.ordinal')
-- Only a deduplication hit is absorbed; any other conflict, a taken job_ref included, raises.
ON CONFLICT (namespace_id, idempotency_key) WHERE idempotency_key IS NOT NULL AND parent_job_id IS NULL DO NOTHING
ON CONFLICT (parent_job_id, idempotency_key) WHERE idempotency_key IS NOT NULL AND parent_job_id IS NOT NULL DO NOTHING;

-- begin with-tags
-- Until the state insert, which comes last, the jobs this call inserted are the only ones under their refs with no state
-- row. A ref the caller supplied may name a job that already exists, and the tags and the answers leave that job as it is.
INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
SELECT
    4 /* EntityCode.Job */,
    j.job_id,
    json_extract(t.value, '$.tag_name'),
    json_extract(t.value, '$.tag_value'),
    json_extract(t.value, '$.tag_value_search')
FROM jsonb_each(@p_tags) t
JOIN {{schema}}.jobs j ON j.job_ref = json_extract(t.value, '$.job_ref')
WHERE NOT EXISTS (
    SELECT 1 FROM {{schema}}.jobs_state x
    WHERE x.job_id = j.job_id
);
-- end with-tags

SELECT
    json_extract(r.value, '$.ordinal') AS ordinal,
    COALESCE(ins.job_id, ex.job_id, exc.job_id) AS job_id,
    COALESCE(ins.job_ref, ex.job_ref, exc.job_ref) AS job_ref,
    CASE
        WHEN ins.job_id IS NOT NULL
            THEN 1 /* EnqueueJobAction.Inserted */
        ELSE 2 /* EnqueueJobAction.Deduplicated */
    END AS action
FROM jsonb_each(@p_rows) r
LEFT JOIN {{schema}}.jobs ins
    ON
        ins.job_ref = json_extract(r.value, '$.job_ref')
        AND NOT EXISTS (
            SELECT 1 FROM {{schema}}.jobs_state x
            WHERE x.job_id = ins.job_id
        )
LEFT JOIN {{schema}}.jobs ex
    ON
        json_extract(r.value, '$.idempotency_key') IS NOT NULL
        AND json_extract(r.value, '$.parent_job_id') IS NULL
        AND ex.parent_job_id IS NULL
        AND ex.idempotency_key = json_extract(r.value, '$.idempotency_key')
        AND ex.namespace_id = (
            SELECT ns.namespace_id FROM {{schema}}.namespaces ns
            WHERE ns.namespace_name = json_extract(r.value, '$.namespace_name')
        )
LEFT JOIN {{schema}}.jobs exc
    ON
        json_extract(r.value, '$.idempotency_key') IS NOT NULL
        AND json_extract(r.value, '$.parent_job_id') IS NOT NULL
        AND exc.parent_job_id = json_extract(r.value, '$.parent_job_id')
        AND exc.idempotency_key = json_extract(r.value, '$.idempotency_key')
ORDER BY json_extract(r.value, '$.ordinal');

-- A lane's inserted rows take the top of the range the upsert moved its counter past, in ordinal order, and only
-- the first enters Ready, when no unfinished member is already there. The existence probe reads the table before
-- this statement's own rows land, so the batch's rows are ranked by the window instead.
INSERT INTO {{schema}}.jobs_state (
    job_id,
    namespace_id,
    lane_id,
    lane_position,
    job_status_code,
    job_priority_code,
    next_run_at_utc,
    execution_number,
    failure_count,
    retention_until_utc,
    modified_at_utc,
    version
)
SELECT
    j.job_id,
    j.namespace_id,
    l.lane_id,
    l.last_position + 1 - ROW_NUMBER() OVER (PARTITION BY l.lane_id ORDER BY json_extract(r.value, '$.ordinal') DESC),
    CASE
        WHEN
            l.lane_id IS NOT NULL
            AND (
                ROW_NUMBER() OVER (PARTITION BY l.lane_id ORDER BY json_extract(r.value, '$.ordinal')) > 1
                OR EXISTS (
                    SELECT 1
                    FROM {{schema}}.jobs_state m
                    WHERE
                        m.lane_id = l.lane_id
                        AND m.lane_id IS NOT NULL
                        AND m.job_status_code IN (
                            10 /* JobStatusCode.Ready */, 15 /* JobStatusCode.Blocked */, 20 /* JobStatusCode.Suspended */,
                            30 /* JobStatusCode.Paused */, 50 /* JobStatusCode.Executing */
                        )
                )
            )
            THEN 15 /* JobStatusCode.Blocked */
        ELSE 10 /* JobStatusCode.Ready */
    END,
    COALESCE(json_extract(r.value, '$.job_priority_code_override'), jd.job_priority_code_effective),
    COALESCE(
        json_extract(r.value, '$.next_run_at_utc'),
        {{now}} + (COALESCE(json_extract(r.value, '$.delay_seconds'), 0)) * 1000
    ),
    0,
    0,
    NULL,
    {{now}},
    0
FROM jsonb_each(@p_rows) r
JOIN {{schema}}.jobs j ON j.job_ref = json_extract(r.value, '$.job_ref')
JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
LEFT JOIN {{schema}}.lanes l
    ON
        l.namespace_id = j.namespace_id
        AND l.lane_name = COALESCE(json_extract(r.value, '$.lane_name'), jd.lane_name)
WHERE NOT EXISTS (
    SELECT 1 FROM {{schema}}.jobs_state x
    WHERE x.job_id = j.job_id
);
