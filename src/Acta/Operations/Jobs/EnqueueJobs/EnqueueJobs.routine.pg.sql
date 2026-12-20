/* Lock order: the batch's lanes in id order, the parent's jobs_state row (when fenced), then the parent jobs
   rows in id order (docs/sql-internals.md, "Lane lock order", "Job lock order" and "Execution fence"). */
/* The arrays are the binder's, one element per row of the batch, and are not validated. */
CREATE OR REPLACE FUNCTION {{schema}}.enqueue_jobs(
    p_b_ordinal INT4 [],
    p_b_job_ref UUID [],
    p_b_namespace_name VARCHAR [],
    p_b_job_name VARCHAR [],
    p_b_idempotency_key VARCHAR [],
    p_b_correlation_key VARCHAR [],
    p_b_job_priority_code_override SMALLINT [],
    p_b_input_format_id SMALLINT [],
    p_b_input BYTEA [],
    p_b_concurrency_key VARCHAR [],
    p_b_next_run_at_utc TIMESTAMPTZ [],
    p_b_delay_seconds INT4 [],
    p_b_parent_job_id BIGINT [],
    p_b_tenant_name VARCHAR [],
    p_b_tenant_override BOOLEAN [],
    p_tag_ordinal INT4 [],
    p_tag_name VARCHAR [],
    p_tag_value VARCHAR [],
    p_tag_value_search VARCHAR [],
    p_b_lane_name VARCHAR [] DEFAULT NULL,
    p_plain BOOLEAN DEFAULT FALSE,
    p_parent_execution_number BIGINT DEFAULT NULL,
    p_parent_worker_id INT4 DEFAULT NULL
)
RETURNS TABLE (ordinal INT4, job_id BIGINT, job_ref UUID, action INT4)
LANGUAGE plpgsql
AS $$
DECLARE
    batch_count INT4;
    route_count INT4;
    resolved_count INT4;
    laned_count INT4;
    ns_active_count INT4;
    retired_count INT4;
    tenant_req_count INT4;
    tenant_count INT4;
    parent_count INT4;
    parent_live INT4;
    parent_locked INT4;
    v_fence_parent_id BIGINT;
    v_distinct_parents INT4;
    v_fence_live INT4;
    lane_count INT4;
    locked_count INT4;
    held_by_other_tenant BOOLEAN;
    v_lane VARCHAR [];
    -- The batch's lanes in namespace and name order, and the ones the last lock statement held, in id order.
    v_lane_ns INT4 [];
    v_lane_ns_name VARCHAR [];
    v_lane_name VARCHAR [];
    v_locked_id BIGINT [];
    v_locked_ns_name VARCHAR [];
    v_locked_name VARCHAR [];
    v_locked_busy BOOLEAN [];
    v_locked_last BIGINT [];
    -- The staged batch: element i of every array is one row, in job id order.
    s_job_id BIGINT [];
    s_ordinal INT4 [];
    s_job_ref UUID [];
    s_parent_job_id BIGINT [];
    s_lineage_root_job_id BIGINT [];
    s_idempotency_key VARCHAR [];
    s_correlation_key VARCHAR [];
    s_namespace_id INT4 [];
    s_definition_id INT4 [];
    s_tenant_id INT4 [];
    s_input_format_id SMALLINT [];
    s_input BYTEA [];
    s_concurrency_key VARCHAR [];
    s_event_recording_code SMALLINT [];
    s_job_priority_code SMALLINT [];
    s_next_run_at_utc TIMESTAMPTZ [];
    s_lane_id BIGINT [];
    s_lane_position BIGINT [];
    s_lane_busy BOOLEAN [];
    s_inserted BOOLEAN [];
    s_held_id BIGINT [];
    s_held_ref UUID [];
    v_root_ids BIGINT [];
    -- A plain batch's distinct routes, resolved once: element i of every array is one route.
    r_namespace_name VARCHAR [];
    r_job_name VARCHAR [];
    r_namespace_id INT4 [];
    r_definition_id INT4 [];
    r_event_recording_code SMALLINT [];
    r_job_priority_code SMALLINT [];
BEGIN
    batch_count := COALESCE(array_length(p_b_ordinal, 1), 0);

    /* A plain batch skips the lane, parent and tenant work below. */
    /* On PostgreSQL the binder marks one, with only unkeyed, untagged, unlaned, tenantless root rows; it resolves
       its distinct routes once and inserts jobs and jobs_state in one statement when no definition supplies a
       default lane. */
    IF p_plain AND p_parent_execution_number IS NULL THEN
        SELECT
            COUNT(*),
            COUNT(jd.definition_id),
            COUNT(*) FILTER (WHERE ns.namespace_status_code = 10 /* NamespaceStatus.Active */),
            COUNT(*) FILTER (WHERE jd.definition_status_code <> 10 /* DefinitionStatus.Active */),
            COUNT(*) FILTER (WHERE jd.tenant_requirement_code = 20 /* TenantRequirement.Required */),
            COUNT(*) FILTER (WHERE jd.lane_name IS NOT NULL),
            array_agg(r.namespace_name),
            array_agg(r.job_name),
            array_agg(ns.namespace_id),
            array_agg(jd.definition_id),
            array_agg(jd.event_recording_code_effective),
            array_agg(jd.job_priority_code_effective)
        INTO route_count, resolved_count, ns_active_count, retired_count, tenant_req_count, laned_count,
            r_namespace_name, r_job_name, r_namespace_id, r_definition_id, r_event_recording_code, r_job_priority_code
        FROM (
            SELECT DISTINCT b.namespace_name, b.job_name
            FROM unnest(p_b_namespace_name, p_b_job_name) AS b(namespace_name, job_name)
        ) r
        LEFT JOIN {{schema}}.namespaces ns ON ns.namespace_name = r.namespace_name
        LEFT JOIN {{schema}}.definitions jd
            ON jd.namespace_id = ns.namespace_id
            AND jd.definition_name = r.job_name;

        IF route_count IS DISTINCT FROM resolved_count THEN
            RAISE EXCEPTION 'ACTA:ENQ_ROUTE_UNKNOWN:Enqueue rejected: one or more rows reference an unknown namespace or job. Have the jobs been deployed there (jobs deploy)?'
                USING ERRCODE = 'P0001';
        END IF;

        IF route_count IS DISTINCT FROM ns_active_count THEN
            RAISE EXCEPTION 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.'
                USING ERRCODE = 'P0001';
        END IF;

        IF retired_count > 0 THEN
            RAISE EXCEPTION 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.'
                USING ERRCODE = 'P0001';
        END IF;

        IF tenant_req_count > 0 THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_REQUIRED:Enqueue rejected: one or more rows target a definition that requires a tenant and carry none.'
                USING ERRCODE = 'P0001';
        END IF;

        IF laned_count = 0 THEN
            RETURN QUERY
            WITH batch AS (
                SELECT
                    b.ordinal,
                    b.job_ref,
                    b.correlation_key,
                    r.namespace_id,
                    r.definition_id,
                    b.input_format_id,
                    b.input,
                    b.concurrency_key,
                    r.event_recording_code,
                    COALESCE(b.priority_override, r.job_priority_code) AS job_priority_code,
                    COALESCE(b.next_run_at_utc, statement_timestamp() + COALESCE(b.delay_seconds, 0) * INTERVAL '1 second') AS next_run_at_utc
                FROM unnest(
                    p_b_ordinal, p_b_job_ref, p_b_namespace_name, p_b_job_name,
                    p_b_correlation_key, p_b_job_priority_code_override,
                    p_b_input_format_id, p_b_input, p_b_concurrency_key,
                    p_b_next_run_at_utc, p_b_delay_seconds
                ) AS b(ordinal, job_ref, namespace_name, job_name,
                    correlation_key, priority_override,
                    input_format_id, input, concurrency_key,
                    next_run_at_utc, delay_seconds)
                INNER JOIN unnest(
                    r_namespace_name, r_job_name, r_namespace_id, r_definition_id, r_event_recording_code, r_job_priority_code
                ) AS r(namespace_name, job_name, namespace_id, definition_id, event_recording_code, job_priority_code)
                    ON r.namespace_name = b.namespace_name AND r.job_name = b.job_name
                ORDER BY b.ordinal
            ),
            inserted_jobs AS (
                INSERT INTO {{schema}}.jobs (
                    job_kind_code,
                    job_ref,
                    lineage_root_job_id,
                    parent_job_id,
                    idempotency_key,
                    correlation_key,
                    namespace_id,
                    definition_id,
                    tenant_id,
                    input_format_id,
                    input,
                    concurrency_key,
                    event_recording_code,
                    created_at_utc)
                SELECT
                    10 /* JobKind.Ordinary */,
                    b.job_ref,
                    NULL,
                    NULL,
                    NULL,
                    b.correlation_key,
                    b.namespace_id,
                    b.definition_id,
                    NULL,
                    b.input_format_id,
                    b.input,
                    b.concurrency_key,
                    b.event_recording_code,
                    statement_timestamp()
                FROM batch b
                RETURNING jobs.job_id, jobs.job_ref
            ),
            -- Read twice below, so built once: each stored job beside its batch row.
            landed AS (
                SELECT i.job_id, b.ordinal, b.job_ref, b.namespace_id, b.job_priority_code, b.next_run_at_utc
                FROM inserted_jobs i
                INNER JOIN batch b ON b.job_ref = i.job_ref
            ),
            state_insert AS (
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
                    version)
                SELECT
                    l.job_id,
                    l.namespace_id,
                    NULL,
                    NULL,
                    10 /* JobStatus.Ready */,
                    l.job_priority_code,
                    l.next_run_at_utc,
                    0,
                    0,
                    NULL,
                    statement_timestamp(),
                    0
                FROM landed l
                ORDER BY l.job_id
                RETURNING 1
            )
            SELECT
                l.ordinal,
                l.job_id,
                l.job_ref,
                1 /* EnqueueJobAction.Inserted */::INT4
            FROM landed l
            ORDER BY l.ordinal;
            RETURN;
        END IF;
    END IF;

    -- Each row's effective lane is its own, else its definition's, read once: a definition registered mid-batch
    -- cannot move a row out of the lane locked for it. The same read counts what the batch holds, so a statement
    -- below that only a child or a named tenant can fail runs for a batch that has one.
    SELECT
        COUNT(*),
        COUNT(*) FILTER (WHERE COALESCE(b.lane, jd.lane_name) IS NOT NULL),
        COUNT(*) FILTER (WHERE ns.namespace_status_code = 10 /* NamespaceStatus.Active */ OR b.parent_job_id IS NOT NULL),
        COUNT(*) FILTER (WHERE jd.definition_status_code <> 10 /* DefinitionStatus.Active */),
        COUNT(b.parent_job_id),
        COUNT(b.tenant_name),
        array_agg(COALESCE(b.lane, jd.lane_name) ORDER BY b.ord)
    INTO resolved_count, laned_count, ns_active_count, retired_count, parent_count, tenant_count, v_lane
    FROM unnest(
        p_b_namespace_name, p_b_job_name, COALESCE(p_b_lane_name, ARRAY[]::VARCHAR []), p_b_parent_job_id, p_b_tenant_name
    ) WITH ORDINALITY AS b(namespace_name, job_name, lane, parent_job_id, tenant_name, ord)
    INNER JOIN {{schema}}.namespaces ns ON ns.namespace_name = b.namespace_name
    INNER JOIN {{schema}}.definitions jd
        ON jd.namespace_id = ns.namespace_id
        AND jd.definition_name = b.job_name;

    IF batch_count IS DISTINCT FROM resolved_count THEN
        RAISE EXCEPTION 'ACTA:ENQ_ROUTE_UNKNOWN:Enqueue rejected: one or more rows reference an unknown namespace or job. Have the jobs been deployed there (jobs deploy)?'
            USING ERRCODE = 'P0001';
    END IF;

    -- A suspended namespace refuses new roots only: a child is the work of a parent already admitted.
    IF batch_count IS DISTINCT FROM ns_active_count THEN
        RAISE EXCEPTION 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.'
            USING ERRCODE = 'P0001';
    END IF;

    IF retired_count > 0 THEN
        RAISE EXCEPTION 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.'
            USING ERRCODE = 'P0001';
    END IF;

    -- Missing lanes are inserted in namespace and name order, then the whole set is locked in id order
    -- (docs/sql-internals.md, "Lane lock order"). An unlaned batch skips all of it.
    lane_count := 0;
    IF laned_count > 0 THEN
        SELECT
            array_agg(d.namespace_id ORDER BY d.namespace_id, d.lane_name),
            array_agg(d.namespace_name ORDER BY d.namespace_id, d.lane_name),
            array_agg(d.lane_name ORDER BY d.namespace_id, d.lane_name),
            COUNT(*)
        INTO v_lane_ns, v_lane_ns_name, v_lane_name, lane_count
        FROM (
            SELECT DISTINCT ns.namespace_id, ns.namespace_name, b.lane AS lane_name
            FROM unnest(p_b_namespace_name, v_lane) AS b(namespace_name, lane)
            INNER JOIN {{schema}}.namespaces ns ON ns.namespace_name = b.namespace_name
            WHERE b.lane IS NOT NULL
        ) d;

        -- Ready versus Blocked is read after the lane locks, which only a per-statement snapshot sees.
        IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'ACTA:ENQ_LANE_ISOLATION:Enqueue rejected: a laned enqueue needs a READ COMMITTED caller transaction.'
                USING ERRCODE = 'P0001';
        END IF;

        LOOP
            INSERT INTO {{schema}}.lanes (namespace_id, lane_name, created_at_utc)
            SELECT e.namespace_id, e.lane_name, statement_timestamp()
            FROM unnest(v_lane_ns, v_lane_name) AS e(namespace_id, lane_name)
            WHERE NOT EXISTS (
                SELECT 1
                FROM {{schema}}.lanes l
                WHERE l.namespace_id = e.namespace_id AND l.lane_name = e.lane_name
            )
            ORDER BY e.namespace_id, e.lane_name
            ON CONFLICT (namespace_id, lane_name) DO NOTHING;

            SELECT
                array_agg(l.lane_id ORDER BY l.lane_id),
                array_agg(e.namespace_name ORDER BY l.lane_id),
                array_agg(l.lane_name ORDER BY l.lane_id)
            INTO v_locked_id, v_locked_ns_name, v_locked_name
            FROM {{schema}}.lanes l
            INNER JOIN unnest(v_lane_ns, v_lane_ns_name, v_lane_name) AS e(namespace_id, namespace_name, lane_name)
                ON e.namespace_id = l.namespace_id AND e.lane_name = l.lane_name;

            -- Only a row this statement locked counts, so a lane retention deleted since the read above is created again.
            SELECT COUNT(*) INTO locked_count
            FROM unnest(v_locked_id) AS k(lane_id)
            CROSS JOIN LATERAL (
                SELECT 1
                FROM {{schema}}.lanes l
                WHERE l.lane_id = k.lane_id
                FOR UPDATE OF l
            ) locked_rows;

            EXIT WHEN locked_count = lane_count;
        END LOOP;

        -- Under the lane locks, one probe per lane records whether an unfinished member is already there.
        SELECT array_agg(
            EXISTS (
                SELECT 1
                FROM {{schema}}.jobs_state m
                WHERE
                    m.lane_id = e.lane_id
                    AND m.lane_id IS NOT NULL
                    AND m.job_status_code IN (
                        10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                        30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                    )
            )
            ORDER BY e.lane_id)
        INTO v_locked_busy
        FROM unnest(v_locked_id) AS e(lane_id);

        /* Each lane hands the batch one range of positions. */
        /* One position for every row naming it. */
        WITH moved AS (
            UPDATE {{schema}}.lanes l
            SET last_position = l.last_position + w.row_count
            FROM (
                SELECT e.lane_id, COUNT(*) AS row_count
                FROM unnest(p_b_namespace_name, v_lane) AS b(namespace_name, lane)
                INNER JOIN unnest(v_locked_ns_name, v_locked_name, v_locked_id) AS e(namespace_name, lane_name, lane_id)
                    ON e.namespace_name = b.namespace_name AND e.lane_name = b.lane
                GROUP BY e.lane_id
            ) w
            WHERE l.lane_id = w.lane_id
            RETURNING l.lane_id, l.last_position
        )
        SELECT array_agg(m.last_position ORDER BY m.lane_id)
        INTO v_locked_last
        FROM moved m;
    END IF;

    IF p_parent_execution_number IS NOT NULL THEN
        /* A child batch its parent's handler starts lands only while that attempt holds the parent's row
           (docs/sql-internals.md, "Job lock order" and "Execution fence"). */
        /* PostgreSQL share-locks that row after lanes and before the parent's jobs row. */
        SELECT MIN(b.parent_job_id), COUNT(DISTINCT b.parent_job_id)
        INTO v_fence_parent_id, v_distinct_parents
        FROM unnest(p_b_parent_job_id) AS b(parent_job_id)
        WHERE b.parent_job_id IS NOT NULL;

        IF parent_count <> batch_count OR v_distinct_parents <> 1 OR v_fence_parent_id IS NULL THEN
            RAISE EXCEPTION 'Enqueue rejected: a fenced enqueue_jobs batch must carry one non-null parent_job_id across all rows.'
                USING ERRCODE = 'P0001';
        END IF;

        SELECT 1 INTO v_fence_live
        FROM {{schema}}.jobs_state pr
        WHERE
            pr.job_id = v_fence_parent_id
            AND pr.job_status_code = 50 /* JobStatus.Executing */
            AND pr.execution_number = p_parent_execution_number
            AND pr.leased_by_worker_id IS NOT DISTINCT FROM p_parent_worker_id
        FOR SHARE;

        IF v_fence_live IS NULL THEN
            RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:enqueue_jobs: the parent job is no longer executing this attempt.'
                USING ERRCODE = 'P0001';
        END IF;
    END IF;

    IF parent_count > 0 THEN
        IF v_fence_parent_id IS NOT NULL THEN
            /* FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order"). */
            SELECT 1 INTO parent_locked
            FROM {{schema}}.jobs j
            WHERE j.job_id = v_fence_parent_id
            FOR NO KEY UPDATE;

            IF parent_locked IS NULL THEN
                RAISE EXCEPTION 'ACTA:ENQ_PARENT_UNAVAILABLE:Enqueue rejected: one or more child rows reference a missing or terminal parent job.'
                    USING ERRCODE = 'P0001';
            END IF;
        ELSE
            -- An unfenced batch can name several parents: one pass in id order locks each one's jobs row alone, so two
            -- batches naming the same parents never deadlock and no engine pass waits for the batch. The statement after it
            -- reads their status (docs/sql-internals.md, "A read after a lock").
            SELECT COUNT(*) INTO parent_locked
            FROM unnest(ARRAY(
                SELECT DISTINCT b.parent_job_id
                FROM unnest(p_b_parent_job_id) AS b(parent_job_id)
                WHERE b.parent_job_id IS NOT NULL
                ORDER BY b.parent_job_id
            )) AS p(parent_job_id)
            CROSS JOIN LATERAL (
                SELECT 1
                FROM {{schema}}.jobs j
                WHERE j.job_id = p.parent_job_id
                -- FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order").
                FOR NO KEY UPDATE OF j
            ) locked_rows;

            SELECT COUNT(*) INTO parent_live
            FROM unnest(p_b_parent_job_id) AS b(parent_job_id)
            CROSS JOIN LATERAL (
                SELECT pj.job_id
                FROM {{schema}}.jobs pj
                WHERE pj.job_id = b.parent_job_id
                OFFSET 0
            ) pj
            CROSS JOIN LATERAL (
                SELECT pr.job_status_code
                FROM {{schema}}.jobs_state pr
                WHERE pr.job_id = pj.job_id
                OFFSET 0
            ) pr
            WHERE pr.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */);

            IF parent_count IS DISTINCT FROM parent_live THEN
                RAISE EXCEPTION 'ACTA:ENQ_PARENT_UNAVAILABLE:Enqueue rejected: one or more child rows reference a missing or terminal parent job.'
                    USING ERRCODE = 'P0001';
            END IF;
        END IF;
    END IF;

    -- Tenant checks run after the parent execution fence so a superseded attempt is always refused as fenced rather
    -- than masked by a later tenant suspension.
    IF tenant_count > 0 THEN
        IF EXISTS (
            SELECT 1 FROM unnest(p_b_tenant_name) AS b(tenant_name)
            WHERE
                b.tenant_name IS NOT NULL
                AND NOT EXISTS (SELECT 1 FROM {{schema}}.tenants t WHERE t.tenant_name = b.tenant_name)
        ) THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_UNKNOWN:Enqueue rejected: one or more rows reference an unknown tenant.'
                USING ERRCODE = 'P0001';
        END IF;

        IF EXISTS (
            SELECT 1 FROM unnest(p_b_tenant_name) AS b(tenant_name)
            JOIN {{schema}}.tenants t ON t.tenant_name = b.tenant_name
            WHERE
                b.tenant_name IS NOT NULL
                AND t.tenant_status_code <> 10 /* TenantStatus.Active */
        ) THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_SUSPENDED:Enqueue rejected: one or more rows reference a suspended tenant.'
                USING ERRCODE = 'P0001';
        END IF;
    END IF;

    IF EXISTS (
        SELECT 1
        FROM unnest(p_b_namespace_name, p_b_job_name, p_b_tenant_name, p_b_parent_job_id)
            AS b(namespace_name, job_name, tenant_name, parent_job_id)
        INNER JOIN {{schema}}.namespaces ns ON ns.namespace_name = b.namespace_name
        INNER JOIN {{schema}}.definitions jd ON jd.namespace_id = ns.namespace_id AND jd.definition_name = b.job_name
        LEFT JOIN LATERAL (
            SELECT p.tenant_id
            FROM {{schema}}.jobs p
            WHERE p.job_id = b.parent_job_id
        ) pj ON b.parent_job_id IS NOT NULL
        WHERE
            jd.tenant_requirement_code = 20 /* TenantRequirement.Required */
            AND b.tenant_name IS NULL
            AND pj.tenant_id IS NULL
    ) THEN
        RAISE EXCEPTION 'ACTA:ENQ_TENANT_REQUIRED:Enqueue rejected: one or more rows target a definition that requires a tenant and carry none.'
            USING ERRCODE = 'P0001';
    END IF;

    IF tenant_count > 0 THEN
        IF EXISTS (
            SELECT 1
            FROM unnest(p_b_namespace_name, p_b_job_name, p_b_tenant_name) AS b(namespace_name, job_name, tenant_name)
            INNER JOIN {{schema}}.namespaces ns ON ns.namespace_name = b.namespace_name
            INNER JOIN {{schema}}.definitions jd ON jd.namespace_id = ns.namespace_id AND jd.definition_name = b.job_name
            WHERE
                jd.tenant_requirement_code = 30 /* TenantRequirement.Forbidden */
                AND b.tenant_name IS NOT NULL
        ) THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_FORBIDDEN:Enqueue rejected: one or more rows target a definition that forbids a tenant and name one.'
                USING ERRCODE = 'P0001';
        END IF;

        IF parent_count > 0 AND EXISTS (
            SELECT 1
            FROM unnest(p_b_tenant_name, p_b_parent_job_id, p_b_tenant_override) AS b(tenant_name, parent_job_id, tenant_override)
            INNER JOIN {{schema}}.tenants t ON t.tenant_name = b.tenant_name
            INNER JOIN LATERAL (
                SELECT p.tenant_id
                FROM {{schema}}.jobs p
                WHERE p.job_id = b.parent_job_id
            ) pj ON TRUE
            WHERE
                b.parent_job_id IS NOT NULL
                AND NOT b.tenant_override
                AND pj.tenant_id IS NOT NULL
                AND pj.tenant_id <> t.tenant_id
        ) THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: one or more child rows name a TenantName that differs from the parent tenant without an explicit override.'
                USING ERRCODE = 'P0001';
        END IF;
    END IF;

    /* Job-id order equals the batch's ordinal order. */
    /* PostgreSQL draws the ids first and hands them out by rank, so the order holds however the sequence calls
       interleave. The sequence is named as a regclass: CockroachDB resolves a text name on every row. */
    WITH drawn AS (
        SELECT nextval('{{schema}}.jobs_job_id_seq'::REGCLASS) AS job_id
        FROM generate_series(1, batch_count)
    ),
    ranked_ids AS (
        SELECT d.job_id, row_number() OVER (ORDER BY d.job_id) AS rn
        FROM drawn d
    ),
    batch_rows AS (
        SELECT
            b.*,
            el.lane_id,
            el.busy AS lane_busy,
            -- A lane's rows take the top of the range its counter moved past, in ordinal order.
            el.last_position + 1 - row_number() OVER (PARTITION BY el.lane_id ORDER BY b.ordinal DESC) AS lane_position,
            row_number() OVER (ORDER BY b.ordinal) AS rn
        FROM unnest(
            p_b_ordinal, p_b_job_ref, p_b_namespace_name, p_b_job_name,
            p_b_idempotency_key, p_b_correlation_key, p_b_job_priority_code_override,
            p_b_input_format_id, p_b_input, p_b_concurrency_key, p_b_next_run_at_utc,
            p_b_delay_seconds, p_b_parent_job_id, p_b_tenant_name, v_lane
        ) AS b(ordinal, job_ref, namespace_name, job_name,
            idempotency_key, correlation_key, priority_override,
            input_format_id, input, concurrency_key, next_run_at_utc,
            delay_seconds, parent_job_id, tenant_name, lane)
        -- The locked lanes join the batch here, by namespace name, before any catalog join: a generic plan sizes the two
        -- arrays alike and hashes one, where after the catalog joins it can rescan the lane array once per row.
        LEFT JOIN unnest(v_locked_ns_name, v_locked_name, v_locked_id, v_locked_busy, v_locked_last)
            AS el(namespace_name, lane_name, lane_id, busy, last_position)
            ON el.namespace_name = b.namespace_name AND el.lane_name = b.lane
    ),
    staged AS (
        SELECT
            ri.job_id,
            b.ordinal,
            b.job_ref,
            b.parent_job_id,
            CASE WHEN b.parent_job_id IS NOT NULL THEN COALESCE(pj.lineage_root_job_id, pj.job_id) END AS lineage_root_job_id,
            b.idempotency_key,
            COALESCE(b.correlation_key, pj.correlation_key) AS correlation_key,
            ns.namespace_id,
            jd.definition_id,
            -- A named tenant passed the Forbidden check above; a definition that turned Forbidden since must not drop it.
            CASE
                WHEN b.tenant_name IS NOT NULL THEN t.tenant_id
                WHEN jd.tenant_requirement_code = 30 /* TenantRequirement.Forbidden */ THEN NULL
                ELSE pj.tenant_id
            END AS tenant_id,
            b.input_format_id,
            b.input,
            b.concurrency_key,
            jd.event_recording_code_effective AS event_recording_code,
            COALESCE(b.priority_override, jd.job_priority_code_effective) AS job_priority_code,
            COALESCE(b.next_run_at_utc, statement_timestamp() + COALESCE(b.delay_seconds, 0) * INTERVAL '1 second') AS next_run_at_utc,
            b.lane_id,
            b.lane_position,
            b.lane_busy
        FROM batch_rows b
        INNER JOIN ranked_ids ri ON ri.rn = b.rn
        -- By name alone, every status judged above: a status filter here would drop the row of a namespace suspended
        -- while the batch waited, committing the rest, or store a named tenant's job without its tenant.
        INNER JOIN {{schema}}.namespaces ns ON ns.namespace_name = b.namespace_name
        INNER JOIN {{schema}}.definitions jd ON jd.namespace_id = ns.namespace_id AND jd.definition_name = b.job_name
        LEFT JOIN {{schema}}.tenants t ON t.tenant_name = b.tenant_name
        LEFT JOIN LATERAL (
            SELECT p.job_id, p.lineage_root_job_id, p.correlation_key, p.tenant_id
            FROM {{schema}}.jobs p
            WHERE p.job_id = b.parent_job_id
        ) pj ON b.parent_job_id IS NOT NULL
    )
    SELECT
        array_agg(s.job_id ORDER BY s.job_id),
        array_agg(s.ordinal ORDER BY s.job_id),
        array_agg(s.job_ref ORDER BY s.job_id),
        array_agg(s.parent_job_id ORDER BY s.job_id),
        array_agg(s.lineage_root_job_id ORDER BY s.job_id),
        array_agg(s.idempotency_key ORDER BY s.job_id),
        array_agg(s.correlation_key ORDER BY s.job_id),
        array_agg(s.namespace_id ORDER BY s.job_id),
        array_agg(s.definition_id ORDER BY s.job_id),
        array_agg(s.tenant_id ORDER BY s.job_id),
        array_agg(s.input_format_id ORDER BY s.job_id),
        array_agg(s.input ORDER BY s.job_id),
        array_agg(s.concurrency_key ORDER BY s.job_id),
        array_agg(s.event_recording_code ORDER BY s.job_id),
        array_agg(s.job_priority_code ORDER BY s.job_id),
        array_agg(s.next_run_at_utc ORDER BY s.job_id),
        array_agg(s.lane_id ORDER BY s.job_id),
        array_agg(s.lane_position ORDER BY s.job_id),
        array_agg(s.lane_busy ORDER BY s.job_id)
    INTO
        s_job_id, s_ordinal, s_job_ref, s_parent_job_id, s_lineage_root_job_id, s_idempotency_key, s_correlation_key,
        s_namespace_id, s_definition_id, s_tenant_id, s_input_format_id, s_input, s_concurrency_key,
        s_event_recording_code, s_job_priority_code, s_next_run_at_utc, s_lane_id, s_lane_position, s_lane_busy
    FROM staged s;

    -- A child may not wait behind an unfinished ancestor in its own lane: the ancestor waits for it.
    IF lane_count > 0 AND parent_count > 0 THEN
        IF EXISTS (
            WITH RECURSIVE ancestors AS (
                SELECT e.lane_id, a.job_id, a.parent_job_id
                FROM unnest(s_lane_id, s_parent_job_id) AS e(lane_id, parent_job_id)
                CROSS JOIN LATERAL (
                    SELECT a.job_id, a.parent_job_id
                    FROM {{schema}}.jobs a
                    WHERE a.job_id = e.parent_job_id
                    OFFSET 0
                ) a
                WHERE e.lane_id IS NOT NULL
                UNION ALL
                SELECT c.lane_id, a.job_id, a.parent_job_id
                FROM ancestors c
                CROSS JOIN LATERAL (
                    SELECT a.job_id, a.parent_job_id
                    FROM {{schema}}.jobs a
                    WHERE a.job_id = c.parent_job_id
                    OFFSET 0
                ) a
            )
            SELECT 1
            FROM ancestors c
            CROSS JOIN LATERAL (
                SELECT ar.lane_id, ar.job_status_code
                FROM {{schema}}.jobs_state ar
                WHERE ar.job_id = c.job_id
                OFFSET 0
            ) ar
            WHERE
                ar.lane_id = c.lane_id
                AND ar.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
        ) THEN
            RAISE EXCEPTION 'ACTA:ENQ_ANCESTOR_LANE:Enqueue rejected: one or more child rows name the lane of an unfinished ancestor, so they would wait behind the ancestor that waits for them.'
                USING ERRCODE = 'P0001';
        END IF;
    END IF;

    -- The roots, then the children with the tag and state rows of both, since CockroachDB writes a table once a
    -- statement. A later statement reads the outcomes: a row skipped because a concurrent producer committed its key
    -- while this one waited is invisible to the inserting statement's snapshot (the register_tenant pattern).
    WITH inserted_root AS (
        INSERT INTO {{schema}}.jobs (
            job_kind_code,
            job_id,
            job_ref,
            lineage_root_job_id,
            parent_job_id,
            idempotency_key,
            correlation_key,
            namespace_id,
            definition_id,
            tenant_id,
            input_format_id,
            input,
            concurrency_key,
            event_recording_code,
            created_at_utc)
        OVERRIDING SYSTEM VALUE
        SELECT
            10 /* JobKind.Ordinary */,
            e.job_id,
            e.job_ref,
            NULL,
            NULL,
            e.idempotency_key,
            e.correlation_key,
            e.namespace_id,
            e.definition_id,
            e.tenant_id,
            e.input_format_id,
            e.input,
            e.concurrency_key,
            e.event_recording_code,
            statement_timestamp()
        FROM unnest(
            s_job_id, s_job_ref, s_parent_job_id, s_idempotency_key, s_correlation_key, s_namespace_id,
            s_definition_id, s_tenant_id, s_input_format_id, s_input, s_concurrency_key, s_event_recording_code
        ) AS e(job_id, job_ref, parent_job_id, idempotency_key, correlation_key, namespace_id,
            definition_id, tenant_id, input_format_id, input, concurrency_key, event_recording_code)
        WHERE e.parent_job_id IS NULL
        ORDER BY e.namespace_id, e.idempotency_key NULLS LAST, e.job_id
        ON CONFLICT (namespace_id, idempotency_key)
            WHERE idempotency_key IS NOT NULL AND parent_job_id IS NULL
            DO NOTHING
        RETURNING jobs.job_id
    )
    SELECT array_agg(r.job_id) INTO v_root_ids FROM inserted_root r;

    WITH inserted_child AS (
        INSERT INTO {{schema}}.jobs (
            job_kind_code,
            job_id,
            job_ref,
            lineage_root_job_id,
            parent_job_id,
            idempotency_key,
            correlation_key,
            namespace_id,
            definition_id,
            tenant_id,
            input_format_id,
            input,
            concurrency_key,
            event_recording_code,
            created_at_utc)
        OVERRIDING SYSTEM VALUE
        SELECT
            10 /* JobKind.Ordinary */,
            e.job_id,
            e.job_ref,
            e.lineage_root_job_id,
            e.parent_job_id,
            e.idempotency_key,
            e.correlation_key,
            e.namespace_id,
            e.definition_id,
            e.tenant_id,
            e.input_format_id,
            e.input,
            e.concurrency_key,
            e.event_recording_code,
            statement_timestamp()
        FROM unnest(
            s_job_id, s_job_ref, s_lineage_root_job_id, s_parent_job_id, s_idempotency_key, s_correlation_key,
            s_namespace_id, s_definition_id, s_tenant_id, s_input_format_id, s_input, s_concurrency_key, s_event_recording_code
        ) AS e(job_id, job_ref, lineage_root_job_id, parent_job_id, idempotency_key, correlation_key,
            namespace_id, definition_id, tenant_id, input_format_id, input, concurrency_key, event_recording_code)
        WHERE e.parent_job_id IS NOT NULL
        ORDER BY e.parent_job_id, e.idempotency_key NULLS LAST, e.job_id
        ON CONFLICT (parent_job_id, idempotency_key)
            WHERE idempotency_key IS NOT NULL AND parent_job_id IS NOT NULL
            DO NOTHING
        RETURNING jobs.job_id
    ),
    staged AS (
        SELECT *
        FROM unnest(s_job_id, s_ordinal, s_namespace_id, s_job_priority_code, s_next_run_at_utc, s_lane_id, s_lane_position, s_lane_busy)
            AS e(job_id, ordinal, namespace_id, job_priority_code, next_run_at_utc, lane_id, lane_position, lane_busy)
    ),
    inserted AS (
        SELECT r.job_id FROM unnest(COALESCE(v_root_ids, ARRAY[]::BIGINT [])) AS r(job_id)
        UNION ALL
        SELECT c.job_id FROM inserted_child c
    ),
    tag_insert AS (
        INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
        SELECT 4 /* EntityKind.Job */, e.job_id, t.tag_name, t.tag_value, t.tag_value_search
        FROM unnest(p_tag_ordinal, p_tag_name, p_tag_value, p_tag_value_search) AS t(ordinal, tag_name, tag_value, tag_value_search)
        INNER JOIN staged e ON e.ordinal = t.ordinal
        INNER JOIN inserted i ON i.job_id = e.job_id
        RETURNING 1
    ),
    /* A laned row enters Ready only as the first inserted row of its lane with no unfinished member already there;
       every later one waits as Blocked. */
    /* The window ranks inserted rows only, because a deduplicated row is decided in this call and lands no
       jobs_state row. */
    state_insert AS (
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
            version)
        SELECT
            e.job_id,
            e.namespace_id,
            e.lane_id,
            e.lane_position,
            CASE
                WHEN e.lane_id IS NOT NULL AND (
                    row_number() OVER (PARTITION BY e.lane_id ORDER BY e.lane_position) > 1
                    OR e.lane_busy
                )
                    THEN 15 /* JobStatus.Blocked */
                ELSE 10 /* JobStatus.Ready */
            END,
            e.job_priority_code,
            e.next_run_at_utc,
            0,
            0,
            NULL,
            statement_timestamp(),
            0
        FROM inserted i
        INNER JOIN staged e ON e.job_id = i.job_id
        RETURNING 1
    )
    SELECT array_agg((i.job_id IS NOT NULL) ORDER BY e.job_id)
    INTO s_inserted
    FROM staged e
    LEFT JOIN inserted i ON i.job_id = e.job_id;

    -- Fast return when every row in the batch inserted cleanly: skips the holder lookup entirely.
    IF NOT COALESCE(FALSE = ANY (s_inserted), FALSE) THEN
        RETURN QUERY
        SELECT
            e.ordinal,
            e.job_id,
            e.job_ref,
            1 /* EnqueueJobAction.Inserted */::INT4
        FROM unnest(s_ordinal, s_job_id, s_job_ref) AS e(ordinal, job_id, job_ref)
        ORDER BY e.ordinal;
        RETURN;
    END IF;

    -- One read both checks and answers each held job, so a purge and a new holder between two reads cannot swap it.
    -- Both lookups use LATERAL ... LIMIT 1 so a cached generic plan always seeks the unique index instead of Seq
    -- Scan.
    SELECT
        array_agg(COALESCE(hr.job_id, hc.job_id) ORDER BY e.job_id),
        array_agg(COALESCE(hr.job_ref, hc.job_ref) ORDER BY e.job_id),
        bool_or(hr.tenant_id <> e.tenant_id)
    INTO s_held_id, s_held_ref, held_by_other_tenant
    FROM unnest(s_job_id, s_inserted, s_namespace_id, s_tenant_id, s_parent_job_id, s_idempotency_key)
        AS e(job_id, inserted, namespace_id, tenant_id, parent_job_id, idempotency_key)
    LEFT JOIN LATERAL (
        SELECT h.job_id, h.job_ref, h.tenant_id
        FROM {{schema}}.jobs h
        WHERE
            NOT e.inserted
            AND e.parent_job_id IS NULL
            AND h.namespace_id = e.namespace_id
            AND h.idempotency_key = e.idempotency_key
            AND h.idempotency_key IS NOT NULL
            AND h.parent_job_id IS NULL
        LIMIT 1
    ) hr ON TRUE
    LEFT JOIN LATERAL (
        SELECT h.job_id, h.job_ref, h.idempotency_key
        FROM {{schema}}.jobs h
        WHERE
            NOT e.inserted
            AND e.parent_job_id IS NOT NULL
            AND h.parent_job_id = e.parent_job_id
            AND h.idempotency_key >= e.idempotency_key
        ORDER BY h.idempotency_key
        LIMIT 1
    ) hc ON hc.idempotency_key = e.idempotency_key;

    -- A holder purged after the insert met it is a serialization failure: the call runs again and finds the key
    -- free.
    IF EXISTS (SELECT 1 FROM unnest(s_inserted, s_held_id) AS e(inserted, held_id) WHERE NOT e.inserted AND e.held_id IS NULL) THEN
        RAISE EXCEPTION 'enqueue_jobs: a job holding an idempotency key is gone.'
            USING ERRCODE = '40001';
    END IF;

    -- A key another tenant's job holds refuses the whole batch, naming neither: the caller learns only that it is
    -- taken.
    IF held_by_other_tenant THEN
        RAISE EXCEPTION 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: one or more rows name an idempotency key another tenant''s job holds.'
            USING ERRCODE = 'P0001';
    END IF;

    RETURN QUERY
    SELECT
        e.ordinal,
        CASE WHEN e.inserted THEN e.job_id ELSE e.held_id END,
        CASE WHEN e.inserted THEN e.job_ref ELSE e.held_ref END,
        CASE WHEN e.inserted
            THEN 1 /* EnqueueJobAction.Inserted */::INT4
            ELSE 2 /* EnqueueJobAction.Deduplicated */::INT4 END
    FROM unnest(s_ordinal, s_job_id, s_job_ref, s_inserted, s_held_id, s_held_ref)
        AS e(ordinal, job_id, job_ref, inserted, held_id, held_ref)
    ORDER BY e.ordinal;
END;
$$;

-- nextval above checks the caller's privilege on the sequence, which the identity default an INSERT takes never
-- does. PUBLIC may draw ids and read the last one drawn, nothing more, so a runtime login needs table privileges
-- only.
GRANT USAGE ON SEQUENCE {{schema}}.jobs_job_id_seq TO PUBLIC;