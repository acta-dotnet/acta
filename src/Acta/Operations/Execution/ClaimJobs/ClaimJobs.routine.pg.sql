CREATE OR REPLACE FUNCTION {{schema}}.claim_jobs(
    p_namespace_id INT4,
    p_leased_by_worker_id INT4,
    p_claim_limit INT4,
    p_lease_ttl_seconds INT4,
    p_excluded_definition_ids INT4[] DEFAULT '{}',
    p_claim_from_utc TIMESTAMPTZ DEFAULT NULL,
    p_claim_from_priority SMALLINT DEFAULT NULL,
    p_claim_lock_key INT4 DEFAULT NULL
)
RETURNS TABLE (
    job_id BIGINT,
    job_ref UUID,
    job_kind_code SMALLINT,
    definition_id INT4,
    parent_job_id BIGINT,
    tenant_id INT4,
    correlation_key VARCHAR,
    concurrency_key VARCHAR,
    input_format_id SMALLINT,
    input BYTEA,
    event_recording_code SMALLINT,
    lane_id BIGINT,
    job_priority_code SMALLINT,
    next_run_at_utc TIMESTAMPTZ,
    execution_number BIGINT,
    failure_count INT4,
    created_at_utc TIMESTAMPTZ,
    db_now TIMESTAMPTZ,
    next_ready_at_utc TIMESTAMPTZ
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_locked_count BIGINT;
    v_now TIMESTAMPTZ;
BEGIN
    /* PostgreSQL lets one session at a time claim in a namespace (docs/sql-internals.md, "Claim lock"): sessions that
       scan the claim index together each pass over the rows the others have just locked. CockroachDB and YugabyteDB
       take no claim lock. */
    IF current_setting('crdb_version', true) IS NULL AND current_setting('server_version') NOT LIKE '%-YB-%' THEN
        SELECT count(locked_rows.locked) INTO v_locked_count
        FROM (SELECT pg_advisory_xact_lock(p_claim_lock_key, p_namespace_id) AS locked) locked_rows;
    END IF;
    -- The claim's instant is read once the lock is held, so a claim that waited claims what came due meanwhile.
    v_now := clock_timestamp();

    RETURN QUERY
    WITH candidates AS (
        -- Pure claim-index scan on ix_jobs_state_claim_ready via the denormalized namespace; concurrency-key admission
        -- is executor-owned (lock store) after the start CAS, and the one jobs lookup is the exclusion below.
        SELECT r.job_id
        FROM {{schema}}.jobs_state r
        WHERE
            r.namespace_id = p_namespace_id
            /* The scan seeks each band, leaves it at its first row not yet due, and returns priority order without a sort. */
            /* PostgreSQL takes one constant array key per band, so no InitPlan runs and the index order stands for the ORDER
               BY. */
            AND r.job_priority_code = ANY (ARRAY[
                100 /* JobPriority.Realtime */,
                90 /* JobPriority.Critical */,
                70 /* JobPriority.High */,
                50 /* JobPriority.Normal */,
                10 /* JobPriority.Bulk */
            ]::SMALLINT[])
            -- The watermark's band ends the scan: the claim before this one never reached a band below it
            -- (docs/sql-internals.md, "Claim watermark"). NULL seeks every band.
            AND r.job_priority_code >= COALESCE(p_claim_from_priority, 0)
            -- ix_jobs_state_claim_ready's filter restated whole: a partial index is matched only against top-level
            -- AND-terms. Ready always carries its due instant (ck_jobs_state_ready_due); a Suspended NULL never comes due.
            AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
            AND r.next_run_at_utc IS NOT NULL
            AND r.next_run_at_utc <= v_now
            -- The worker's watermark starts each band's scan past the dead entries earlier claims left at its head
            -- (docs/sql-internals.md, "Claim watermark"); NULL scans from the head.
            AND r.next_run_at_utc >= COALESCE(p_claim_from_utc, '-infinity'::TIMESTAMPTZ)
            /* Rolling-deploy exclusion: the definitions this worker already bounced for want of a handler. A healthy fleet
               has none, and a healthy claim never reaches the jobs lookup. */
            /* PostgreSQL evaluates the cardinality test first. */
            AND (
                cardinality(p_excluded_definition_ids) = 0
                OR NOT EXISTS (
                    SELECT 1
                    FROM {{schema}}.jobs j
                    WHERE j.job_id = r.job_id AND j.definition_id = ANY (p_excluded_definition_ids)
                )
            )
        ORDER BY
            r.job_priority_code DESC,
            r.next_run_at_utc ASC,
            r.job_id ASC
        LIMIT p_claim_limit
        FOR UPDATE OF r SKIP LOCKED
    ),
    updated AS (
        UPDATE {{schema}}.jobs_state r
        SET
            job_status_code = 50 /* JobStatus.Executing */,
            execution_number = r.execution_number + 1,
            leased_by_worker_id = p_leased_by_worker_id,
            lease_expires_at_utc = v_now + (p_lease_ttl_seconds * INTERVAL '1 second'),
            result_format_id = 0 /* JobPayloadFormat.None */,
            result = NULL,
            modified_at_utc = v_now,
            version = r.version + 1
        FROM candidates c
        JOIN {{schema}}.jobs j ON j.job_id = c.job_id
        WHERE r.job_id = c.job_id
        RETURNING
            r.job_id,
            j.job_ref,
            j.job_kind_code,
            j.definition_id,
            j.parent_job_id,
            j.tenant_id,
            j.correlation_key,
            j.concurrency_key,
            j.input_format_id,
            j.input,
            j.event_recording_code,
            r.lane_id,
            r.job_priority_code,
            r.next_run_at_utc,
            r.execution_number,
            r.failure_count,
            j.created_at_utc
    ),
    clock AS (
        SELECT v_now AS db_now
    )
    SELECT
        u.job_id,
        u.job_ref,
        u.job_kind_code,
        u.definition_id,
        u.parent_job_id,
        u.tenant_id,
        -- Each key is cast to the declared type, which carries no length: CockroachDB holds a PL/pgSQL result to it.
        u.correlation_key::VARCHAR,
        u.concurrency_key::VARCHAR,
        u.input_format_id,
        u.input,
        u.event_recording_code,
        u.lane_id,
        u.job_priority_code,
        u.next_run_at_utc,
        u.execution_number,
        u.failure_count,
        u.created_at_utc,
        -- The claim instant, where the wait the execution records ends.
        v_now AS db_now,
        NULL::TIMESTAMPTZ AS next_ready_at_utc
    FROM updated u
    UNION ALL
    SELECT
        NULL::BIGINT,
        NULL::UUID,
        NULL::SMALLINT,
        NULL::INT4,
        NULL::BIGINT,
        NULL::INT4,
        NULL::VARCHAR,
        NULL::VARCHAR,
        NULL::SMALLINT,
        NULL::BYTEA,
        NULL::SMALLINT,
        NULL::BIGINT,
        NULL::SMALLINT,
        NULL::TIMESTAMPTZ,
        NULL::BIGINT,
        NULL::SMALLINT,
        NULL::TIMESTAMPTZ,
        c.db_now,
        -- The earliest head across the bands: each band's first index row is its earliest instant.
        (SELECT MIN(head.next_run_at_utc)
            FROM unnest(ARRAY[100, 90, 70, 50, 10]::SMALLINT[]) AS band (job_priority_code)
            CROSS JOIN LATERAL (
                SELECT r.next_run_at_utc
                FROM {{schema}}.jobs_state r
                WHERE
                    r.namespace_id = p_namespace_id
                    AND r.job_priority_code = band.job_priority_code
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    -- Excluded rows are invisible to this worker's horizon too: a horizon at or before now is what tells the caller
                    -- to retry at the anti-spin floor, so counting rows this worker will never claim would spin it.
                    AND (
                        cardinality(p_excluded_definition_ids) = 0
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id = ANY (p_excluded_definition_ids)
                        )
                    )
                ORDER BY r.next_run_at_utc
                LIMIT 1
            ) head)
    FROM clock c
    WHERE NOT EXISTS (SELECT 1 FROM updated);
END;
$$;