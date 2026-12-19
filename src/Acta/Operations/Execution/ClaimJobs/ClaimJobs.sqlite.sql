-- SQLite lists every priority band once: the claim seeks each band and the horizon reads each band's head. It
-- reuses session-scoped temp tables without DROP TABLE so sqlite_temp_master stays stable across claims.
CREATE TEMP TABLE IF NOT EXISTS _claim_bands (job_priority_code INTEGER PRIMARY KEY);

DELETE FROM temp._claim_bands WHERE 1 = 1;

INSERT INTO temp._claim_bands (job_priority_code)
VALUES
    (100 /* JobPriority.Realtime */),
    (90 /* JobPriority.Critical */),
    (70 /* JobPriority.High */),
    (50 /* JobPriority.Normal */),
    (10 /* JobPriority.Bulk */);

CREATE TEMP TABLE IF NOT EXISTS _claimed (job_id INTEGER PRIMARY KEY);

DELETE FROM temp._claimed WHERE 1 = 1;

-- SQLite runs one writer at a time and takes no claim lock.
-- Pure claim-index scan on ix_jobs_state_claim_ready via the denormalized namespace; concurrency-key admission
-- is executor-owned (lock store) after the start CAS, and the one jobs lookup is the exclusion below.
INSERT INTO temp._claimed (job_id)
SELECT r.job_id
FROM {{schema}}.jobs_state r
WHERE
    r.namespace_id = @p_namespace_id
    /* The scan seeks each band, leaves it at its first row not yet due, and returns priority order without a sort. */
    /* SQLite takes one IN key per band and seeks the bands in ORDER BY order. */
    /* The watermark's band ends the scan: the claim before this one never reached a band below it
       (docs/sql-internals.md, "Claim watermark"). NULL seeks every band. */
    AND r.job_priority_code IN (
        SELECT b.job_priority_code FROM temp._claim_bands b WHERE b.job_priority_code >= COALESCE(@p_claim_from_priority, 0)
    )
    -- ix_jobs_state_claim_ready's filter restated whole: a partial index is matched only against top-level
    -- AND-terms. Ready always carries its due instant (ck_jobs_state_ready_due); a Suspended NULL never comes due.
    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
    AND r.next_run_at_utc IS NOT NULL
    AND r.next_run_at_utc <= {{now}}
    /* The worker's watermark starts each band's scan past the dead entries earlier claims left at its head
       (docs/sql-internals.md, "Claim watermark"); NULL scans from the head. */
    /* SQLite frees a deleted index entry at once, so the watermark only keeps the claim alike here. Without one the
       scan starts at DateTime.MinValue in epoch milliseconds, so a row due before 1970 is reached. */
    AND r.next_run_at_utc >= COALESCE(@p_claim_from_utc, -62135596800000)
    /* Rolling-deploy exclusion: the definitions this worker already bounced for want of a handler. A healthy fleet
       has none, and a healthy claim never reaches the jobs lookup. */
    /* SQLite takes them as JSON array text, NULL on a healthy fleet, and the NULL test settles the term before the
       jobs lookup. */
    AND (
        @p_excluded_definition_ids IS NULL
        OR NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs j
            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT value FROM json_each(@p_excluded_definition_ids))
        )
    )
ORDER BY
    r.job_priority_code DESC,
    r.next_run_at_utc ASC,
    r.job_id ASC
LIMIT @p_claim_limit;

UPDATE {{schema}}.jobs_state
SET
    job_status_code = 50 /* JobStatus.Executing */,
    execution_number = execution_number + 1,
    leased_by_worker_id = @p_leased_by_worker_id,
    lease_expires_at_utc = {{now}} + (@p_lease_ttl_seconds) * 1000,
    result_format_id = 0 /* JobPayloadFormat.None */,
    result = NULL,
    modified_at_utc = {{now}},
    version = version + 1
WHERE
    job_id IN (SELECT job_id FROM temp._claimed)
    AND job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */);

SELECT
    j.job_id,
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
    j.created_at_utc,
    -- The claim instant, where the wait the execution records ends.
    {{now}} AS db_now,
    NULL AS next_ready_at_utc
FROM {{schema}}.jobs j
JOIN {{schema}}.jobs_state r ON r.job_id = j.job_id
WHERE j.job_id IN (SELECT job_id FROM temp._claimed)
UNION ALL
SELECT
    NULL AS job_id,
    NULL AS job_ref,
    NULL AS job_kind_code,
    NULL AS definition_id,
    NULL AS parent_job_id,
    NULL AS tenant_id,
    NULL AS correlation_key,
    NULL AS concurrency_key,
    NULL AS input_format_id,
    NULL AS input,
    NULL AS event_recording_code,
    NULL AS lane_id,
    NULL AS job_priority_code,
    NULL AS next_run_at_utc,
    NULL AS execution_number,
    NULL AS failure_count,
    NULL AS created_at_utc,
    {{now}} AS db_now,
    -- The earliest head across the bands: each band's first index row is its earliest instant.
    (
        SELECT
            MIN((
                SELECT r.next_run_at_utc
                FROM {{schema}}.jobs_state r
                WHERE
                    r.namespace_id = @p_namespace_id
                    AND r.job_priority_code = b.job_priority_code
                    AND r.job_status_code IN (10 /* JobStatus.Ready */, 20 /* JobStatus.Suspended */)
                    AND r.next_run_at_utc IS NOT NULL
                    -- Excluded rows are invisible to this worker's horizon too: a horizon at or before now is what tells the caller
                    -- to retry at the anti-spin floor, so counting rows this worker will never claim would spin it.
                    AND (
                        @p_excluded_definition_ids IS NULL
                        OR NOT EXISTS (
                            SELECT 1
                            FROM {{schema}}.jobs j
                            WHERE j.job_id = r.job_id AND j.definition_id IN (SELECT value FROM json_each(@p_excluded_definition_ids))
                        )
                    )
                ORDER BY r.next_run_at_utc
                LIMIT 1
            ))
        FROM temp._claim_bands b
    ) AS next_ready_at_utc
WHERE NOT EXISTS (SELECT 1 FROM temp._claimed)
ORDER BY job_id;

DELETE FROM temp._claimed WHERE 1 = 1;

DELETE FROM temp._claim_bands WHERE 1 = 1;
