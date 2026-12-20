/* Only the namespace name and the job name are required; the other parameters default (the job ref is
   server-generated when omitted; the input format defaults json/none by input presence). */
/* Parameter ORDER is fixed: the provider store invokes this function positionally. */
CREATE OR REPLACE FUNCTION {{schema}}.enqueue_job(
    p_job_ref UUID DEFAULT GEN_RANDOM_UUID(),
    p_namespace_name VARCHAR DEFAULT NULL,
    p_job_name VARCHAR DEFAULT NULL,
    p_idempotency_key VARCHAR DEFAULT NULL,
    p_correlation_key VARCHAR DEFAULT NULL,
    p_job_priority_code_override SMALLINT DEFAULT NULL,
    p_input_format_id SMALLINT DEFAULT NULL,
    p_input BYTEA DEFAULT NULL,
    p_concurrency_key VARCHAR DEFAULT NULL,
    p_next_run_at_utc TIMESTAMPTZ DEFAULT NULL,
    p_delay_seconds INT4 DEFAULT NULL,
    p_parent_job_id BIGINT DEFAULT NULL,
    p_tenant_name VARCHAR DEFAULT NULL,
    p_tenant_override BOOLEAN DEFAULT FALSE,
    p_tag_name VARCHAR [] DEFAULT NULL,
    p_tag_value VARCHAR [] DEFAULT NULL,
    p_tag_value_search VARCHAR [] DEFAULT NULL,
    p_lane_name VARCHAR DEFAULT NULL,
    p_parent_execution_number BIGINT DEFAULT NULL,
    p_parent_worker_id INT4 DEFAULT NULL
)
RETURNS TABLE (ordinal INT4, job_id BIGINT, job_ref UUID, action INT4)
LANGUAGE plpgsql
AS $$
DECLARE
    v_ns_id INT4;
    v_ns_status SMALLINT;
    v_def_id INT4;
    v_def_priority SMALLINT;
    v_def_event_recording SMALLINT;
    v_def_status SMALLINT;
    v_def_tenant_req SMALLINT;
    v_tenant_id INT4;
    v_tenant_status SMALLINT;
    v_lineage BIGINT;
    v_parent_corr VARCHAR;
    v_parent_tenant INT4;
    v_parent_live INT4;
    v_job_id BIGINT;
    v_held_id BIGINT;
    v_held_ref UUID;
    v_held_tenant INT4;
    v_lane VARCHAR;
    v_lane_id BIGINT;
    v_lane_position BIGINT;
BEGIN
    -- The claim reads band by band, so a priority between two bands would be stored and never claimed.
    IF p_job_priority_code_override NOT IN (10 /* JobPriority.Bulk */, 50 /* JobPriority.Normal */, 70 /* JobPriority.High */, 90 /* JobPriority.Critical */, 100 /* JobPriority.Realtime */) THEN
        RAISE EXCEPTION 'Enqueue rejected: the job priority is not a priority band (10, 50, 70, 90, 100).'
            USING ERRCODE = 'P0001';
    END IF;

    /* A blank key is a key: every later enqueue with it would deduplicate onto the first job, or share its slot. */
    /* PostgreSQL trims spaces because SQL Server compares strings padded, so both servers refuse the same keys. */
    IF btrim(p_idempotency_key, ' ') = '' OR btrim(p_correlation_key, ' ') = '' OR btrim(p_concurrency_key, ' ') = '' THEN
        RAISE EXCEPTION 'Enqueue rejected: a key is blank. Pass NULL for no key.'
            USING ERRCODE = 'P0001';
    END IF;

    SELECT
        ns.namespace_id,
        ns.namespace_status_code,
        jd.definition_id,
        jd.job_priority_code_effective,
        jd.event_recording_code_effective,
        jd.definition_status_code,
        jd.tenant_requirement_code,
        COALESCE(p_lane_name, jd.lane_name)
    INTO v_ns_id, v_ns_status, v_def_id, v_def_priority, v_def_event_recording, v_def_status, v_def_tenant_req, v_lane
    FROM {{schema}}.namespaces ns
    INNER JOIN {{schema}}.definitions jd ON jd.namespace_id = ns.namespace_id AND jd.definition_name = p_job_name
    WHERE ns.namespace_name = p_namespace_name;

    IF v_def_id IS NULL THEN
        RAISE EXCEPTION 'ACTA:ENQ_ROUTE_UNKNOWN:Enqueue rejected: one or more rows reference an unknown namespace or job. Have the jobs been deployed there (jobs deploy)?'
            USING ERRCODE = 'P0001';
    END IF;

    -- A suspended namespace refuses new roots only: a child is the work of a parent already admitted.
    IF v_ns_status <> 10 /* NamespaceStatus.Active */ AND p_parent_job_id IS NULL THEN
        RAISE EXCEPTION 'ACTA:ENQ_NS_SUSPENDED:Enqueue rejected: one or more rows reference a suspended namespace.'
            USING ERRCODE = 'P0001';
    END IF;

    IF v_def_status <> 10 /* DefinitionStatus.Active */ THEN
        RAISE EXCEPTION 'ACTA:ENQ_DEF_RETIRED:Enqueue rejected: the job definition is retired.'
            USING ERRCODE = 'P0001';
    END IF;

    /* The lane has one mutex, held to the commit against every settle and enqueue in it, so Ready versus Blocked
       below is decided on a stable member set. */
    /* On PostgreSQL the lane row is that mutex: the update that takes the job's position holds it. A lane that
       retention deletes before the lock finds no row here, and the loop inserts it again. */
    IF v_lane IS NOT NULL THEN
        -- Ready versus Blocked is read after the lane lock, which only a per-statement snapshot sees.
        IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'ACTA:ENQ_LANE_ISOLATION:Enqueue rejected: a laned enqueue needs a READ COMMITTED caller transaction.'
                USING ERRCODE = 'P0001';
        END IF;

        LOOP
            UPDATE {{schema}}.lanes l
            SET last_position = l.last_position + 1
            WHERE l.namespace_id = v_ns_id AND l.lane_name = v_lane
            RETURNING l.lane_id AS locked_lane_id, l.last_position AS taken_position INTO v_lane_id, v_lane_position;
            EXIT WHEN v_lane_id IS NOT NULL;

            INSERT INTO {{schema}}.lanes (namespace_id, lane_name, created_at_utc)
            VALUES (v_ns_id, v_lane, statement_timestamp())
            ON CONFLICT (namespace_id, lane_name) DO NOTHING;
        END LOOP;
    END IF;

    IF p_parent_job_id IS NOT NULL THEN
        /* A child its parent's handler starts lands only while that attempt holds the parent's row
           (docs/sql-internals.md, "Job lock order" and "Execution fence"). */
        /* PostgreSQL share-locks that row before the parent's jobs row. */
        IF p_parent_execution_number IS NOT NULL THEN
            SELECT 1 INTO v_parent_live
            FROM {{schema}}.jobs_state pr
            WHERE
                pr.job_id = p_parent_job_id
                AND pr.job_status_code = 50 /* JobStatus.Executing */
                AND pr.execution_number = p_parent_execution_number
                AND pr.leased_by_worker_id IS NOT DISTINCT FROM p_parent_worker_id
            FOR SHARE;

            IF v_parent_live IS NULL THEN
                RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:enqueue_job: the parent job is no longer executing this attempt.'
                    USING ERRCODE = 'P0001';
            END IF;
        END IF;

        /* FOR NO KEY UPDATE, the lock a foreign-key check passes (docs/sql-internals.md, "Job lock order"). */
        SELECT COALESCE(pj.lineage_root_job_id, pj.job_id), pj.correlation_key, pj.tenant_id
        INTO v_lineage, v_parent_corr, v_parent_tenant
        FROM {{schema}}.jobs pj
        INNER JOIN {{schema}}.jobs_state pr ON pr.job_id = pj.job_id
        WHERE
            pj.job_id = p_parent_job_id
            AND pr.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        FOR NO KEY UPDATE OF pj;

        IF p_parent_execution_number IS NULL AND v_lineage IS NOT NULL THEN
            /* The parent's status is read in a statement after the one that locks its jobs row, so a child enqueued behind
               its parent's cancel is refused (docs/sql-internals.md, "A read after a lock"). */
            /* On PostgreSQL the locking read above answered from a snapshot older than a cancel it waited for. A fenced
               child needs no second read: the fence is that read. */
            SELECT 1 INTO v_parent_live
            FROM {{schema}}.jobs_state pr
            WHERE pr.job_id = p_parent_job_id AND pr.job_status_code NOT IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */);

            IF v_parent_live IS NULL THEN
                v_lineage := NULL;
            END IF;
        END IF;

        IF v_lineage IS NULL THEN
            RAISE EXCEPTION 'ACTA:ENQ_PARENT_UNAVAILABLE:Enqueue rejected: one or more child rows reference a missing or terminal parent job.'
                USING ERRCODE = 'P0001';
        END IF;
    END IF;

    -- Tenant checks run after the parent execution fence so a superseded attempt is always refused as fenced rather
    -- than masked by a later tenant suspension.
    IF p_tenant_name IS NOT NULL THEN
        SELECT t.tenant_id, t.tenant_status_code INTO v_tenant_id, v_tenant_status
        FROM {{schema}}.tenants t
        WHERE t.tenant_name = p_tenant_name;

        IF v_tenant_id IS NULL THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_UNKNOWN:Enqueue rejected: one or more rows reference an unknown tenant.'
                USING ERRCODE = 'P0001';
        END IF;

        IF v_tenant_status <> 10 /* TenantStatus.Active */ THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_SUSPENDED:Enqueue rejected: one or more rows reference a suspended tenant.'
                USING ERRCODE = 'P0001';
        END IF;
    END IF;

    IF v_def_tenant_req = 20 /* TenantRequirement.Required */ AND v_tenant_id IS NULL AND v_parent_tenant IS NULL THEN
        RAISE EXCEPTION 'ACTA:ENQ_TENANT_REQUIRED:Enqueue rejected: the job definition requires a tenant and the row carries none.'
            USING ERRCODE = 'P0001';
    END IF;

    IF v_def_tenant_req = 30 /* TenantRequirement.Forbidden */ AND p_tenant_name IS NOT NULL THEN
        RAISE EXCEPTION 'ACTA:ENQ_TENANT_FORBIDDEN:Enqueue rejected: the job definition forbids a tenant and the row names one.'
            USING ERRCODE = 'P0001';
    END IF;

    IF v_tenant_id IS NOT NULL AND v_parent_tenant IS NOT NULL AND v_tenant_id <> v_parent_tenant AND NOT p_tenant_override THEN
        RAISE EXCEPTION 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: a child TenantName differs from the parent tenant without an explicit override.'
            USING ERRCODE = 'P0001';
    END IF;

    IF p_parent_job_id IS NOT NULL THEN
        IF v_lane_id IS NOT NULL AND EXISTS (
            WITH RECURSIVE ancestors AS (
                SELECT a.job_id, a.parent_job_id
                FROM {{schema}}.jobs a
                WHERE a.job_id = p_parent_job_id
                UNION ALL
                SELECT a.job_id, a.parent_job_id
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
                ar.lane_id = v_lane_id
                AND ar.job_status_code IN (
                    10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                    30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                )
        ) THEN
            RAISE EXCEPTION 'ACTA:ENQ_ANCESTOR_LANE:Enqueue rejected: a child names the lane of an unfinished ancestor, so it would wait behind the ancestor that waits for it.'
                USING ERRCODE = 'P0001';
        END IF;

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
        VALUES (
            10 /* JobKind.Ordinary */,
            p_job_ref,
            v_lineage,
            p_parent_job_id,
            p_idempotency_key,
            COALESCE(p_correlation_key, v_parent_corr),
            v_ns_id,
            v_def_id,
            CASE WHEN v_def_tenant_req = 30 /* TenantRequirement.Forbidden */ THEN NULL
                ELSE COALESCE(v_tenant_id, v_parent_tenant) END,
            COALESCE(p_input_format_id, CASE WHEN p_input IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END),
            p_input,
            p_concurrency_key,
            v_def_event_recording,
            statement_timestamp())
        ON CONFLICT (parent_job_id, idempotency_key)
            WHERE idempotency_key IS NOT NULL AND parent_job_id IS NOT NULL
            DO NOTHING
        RETURNING jobs.job_id AS inserted_job_id INTO v_job_id;
    ELSE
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
        VALUES (
            10 /* JobKind.Ordinary */,
            p_job_ref,
            NULL,
            NULL,
            p_idempotency_key,
            p_correlation_key,
            v_ns_id,
            v_def_id,
            v_tenant_id,
            COALESCE(p_input_format_id, CASE WHEN p_input IS NULL THEN 0 /* JobPayloadFormat.None */ ELSE 1 /* JobPayloadFormat.Json */ END),
            p_input,
            p_concurrency_key,
            v_def_event_recording,
            statement_timestamp())
        ON CONFLICT (namespace_id, idempotency_key)
            WHERE idempotency_key IS NOT NULL AND parent_job_id IS NULL
            DO NOTHING
        RETURNING jobs.job_id AS inserted_job_id INTO v_job_id;
    END IF;

    IF v_job_id IS NOT NULL THEN
        -- Three empty arrays are a job with no tags, which runs no statement for them.
        IF COALESCE(array_length(p_tag_name, 1), array_length(p_tag_value, 1), array_length(p_tag_value_search, 1)) IS NOT NULL THEN
            INSERT INTO {{schema}}.tags (entity_code, entity_id, tag_name, tag_value, tag_value_search)
            SELECT 4 /* EntityKind.Job */, v_job_id, t.tag_name, t.tag_value, t.tag_value_search
            FROM unnest(
                COALESCE(p_tag_name, ARRAY[]::VARCHAR []),
                COALESCE(p_tag_value, ARRAY[]::VARCHAR []),
                COALESCE(p_tag_value_search, ARRAY[]::VARCHAR [])
            ) AS t(tag_name, tag_value, tag_value_search);
        END IF;

        -- A laned job enters Ready only when no member of its lane is unfinished; otherwise it waits as Blocked, keeping
        -- its due instant for when the settle ahead of it promotes it.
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
        VALUES (
            v_job_id,
            v_ns_id,
            v_lane_id,
            v_lane_position,
            CASE
                WHEN v_lane_id IS NOT NULL AND EXISTS (
                    SELECT 1
                    FROM {{schema}}.jobs_state m
                    WHERE
                        m.lane_id = v_lane_id
                        AND m.lane_id IS NOT NULL
                        AND m.job_status_code IN (
                            10 /* JobStatus.Ready */, 15 /* JobStatus.Blocked */, 20 /* JobStatus.Suspended */,
                            30 /* JobStatus.Paused */, 50 /* JobStatus.Executing */
                        )
                )
                    THEN 15 /* JobStatus.Blocked */
                ELSE 10 /* JobStatus.Ready */
            END,
            COALESCE(p_job_priority_code_override, v_def_priority),
            COALESCE(p_next_run_at_utc, statement_timestamp() + COALESCE(p_delay_seconds, 0) * INTERVAL '1 second'),
            0,
            0,
            NULL,
            statement_timestamp(),
            0);

        RETURN QUERY SELECT 0::INT4, v_job_id, p_job_ref, 1 /* EnqueueJobAction.Inserted */::INT4;
    ELSE
        -- One read both checks and answers the held job, so a purge and a new holder between two reads cannot swap it.
        -- Root and child lookups are split so a cached generic plan always seeks its partial unique index.
        IF p_parent_job_id IS NULL THEN
            SELECT j.job_id AS held_job_id, j.job_ref AS held_job_ref, j.tenant_id INTO v_held_id, v_held_ref, v_held_tenant
            FROM {{schema}}.jobs j
            WHERE
                j.namespace_id = v_ns_id
                AND j.idempotency_key = p_idempotency_key
                AND j.idempotency_key IS NOT NULL
                AND j.parent_job_id IS NULL;
        ELSE
            SELECT j.job_id AS held_job_id, j.job_ref AS held_job_ref, j.tenant_id INTO v_held_id, v_held_ref, v_held_tenant
            FROM {{schema}}.jobs j
            WHERE
                j.parent_job_id = p_parent_job_id
                AND j.idempotency_key = p_idempotency_key
                AND j.idempotency_key IS NOT NULL;
        END IF;

        -- A holder purged after the insert met it is a serialization failure: the call runs again and finds the key
        -- free.
        IF v_held_id IS NULL THEN
            RAISE EXCEPTION 'enqueue_job: the job holding the idempotency key is gone.'
                USING ERRCODE = '40001';
        END IF;

        -- A key another tenant's job holds is refused, naming neither: the caller learns only that it is taken.
        IF p_parent_job_id IS NULL AND v_held_tenant <> v_tenant_id THEN
            RAISE EXCEPTION 'ACTA:ENQ_TENANT_MISMATCH:Enqueue rejected: the idempotency key belongs to another tenant''s job.'
                USING ERRCODE = 'P0001';
        END IF;

        RETURN QUERY SELECT 0::INT4, v_held_id, v_held_ref, 2 /* EnqueueJobAction.Deduplicated */::INT4;
    END IF;
END;
$$;