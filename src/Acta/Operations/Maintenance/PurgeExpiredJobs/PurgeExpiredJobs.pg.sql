-- One batch, one transaction; only the final SELECT selects a column. The batch's jobs are locked in a statement of
-- their own, so every delete after it reads what committed before the lock, an alert a raise landed included
-- (docs/sql-internals.md, "A read after a lock").

/* The namespace's schedule lock, shared, before any row lock (docs/sql-internals.md, "Schedule lock"): a schedule
   written for a stopped recurring job commits before the batch reads or starts after the batch ends. */
SELECT FROM pg_advisory_xact_lock_shared({{schedules_lock_key}}, @p_namespace_id) AS purge_expired_jobs_lock;

/* A batch of this namespace's expired jobs from ix_jobs_state_retention, in its order after the cursor. A full
   batch answers its last candidate, so the next call reads on past it; a shorter one reached the end of the
   expired range and answers no cursor. */
/* Read without locks. */
SELECT FROM set_config('acta.purge_expired_jobs_candidates', COALESCE((SELECT json_agg(k)::TEXT FROM (
    SELECT r.job_id, r.retention_until_utc
    FROM {{schema}}.jobs_state r
    WHERE
        r.namespace_id = @p_namespace_id
        AND r.retention_until_utc IS NOT NULL
        AND r.retention_until_utc < @p_cutoff_utc
        AND (r.retention_until_utc, r.job_id) > (@p_after_retention_utc, @p_after_job_id)
    ORDER BY r.retention_until_utc, r.job_id
    LIMIT @p_batch_size
) k), '[]'), true);

/* A job in a tree stays until its direct parent and every non-permanent ancestor above it (its lineage root
   included, even across a missing middle row) have finished and are due. */
/* Filtered before locking, so kept leaves take no lock. */
SELECT FROM set_config('acta.purge_expired_jobs_eligible', ARRAY(
    WITH RECURSIVE ancestors (candidate_job_id, ancestor_job_id, parent_job_id, job_kind_code, is_direct) AS (
        SELECT j.job_id, a.job_id, a.parent_job_id, a.job_kind_code, TRUE
        FROM json_to_recordset(current_setting('acta.purge_expired_jobs_candidates')::json) AS k (job_id BIGINT)
        INNER JOIN {{schema}}.jobs j ON j.job_id = k.job_id
        INNER JOIN {{schema}}.jobs a ON a.job_id = j.parent_job_id
        WHERE j.parent_job_id IS NOT NULL
        UNION
        SELECT c.candidate_job_id, a.job_id, a.parent_job_id, a.job_kind_code, FALSE
        FROM ancestors c
        INNER JOIN {{schema}}.jobs a ON a.job_id = c.parent_job_id
        WHERE c.parent_job_id IS NOT NULL
    )
    SELECT k.job_id
    FROM json_to_recordset(current_setting('acta.purge_expired_jobs_candidates')::json) AS k (job_id BIGINT)
    INNER JOIN {{schema}}.jobs j ON j.job_id = k.job_id
    WHERE
        -- A job with an undispositioned alert skip stays until the projector replays or supersedes it.
        (
            @p_protected_job_ids IS NULL
            OR NOT EXISTS (
                SELECT 1
                FROM jsonb_to_recordset(@p_protected_job_ids::jsonb) AS p (job_id BIGINT)
                WHERE p.job_id = k.job_id
            )
        )
        AND NOT EXISTS (
            SELECT 1
            FROM ancestors c
            INNER JOIN {{schema}}.jobs_state ar ON ar.job_id = c.ancestor_job_id
            WHERE
                c.candidate_job_id = k.job_id
                AND (c.is_direct OR c.job_kind_code <> 20 /* JobKind.Permanent */)
                AND (
                    ar.job_status_code NOT IN (
                        100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */
                    )
                    OR ar.retention_until_utc IS NULL
                    OR ar.retention_until_utc >= @p_cutoff_utc
                )
        )
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state rs
            INNER JOIN {{schema}}.jobs rj ON rj.job_id = rs.job_id
            WHERE
                rs.job_id = j.lineage_root_job_id
                AND rj.job_kind_code <> 20 /* JobKind.Permanent */
                AND (
                    rs.job_status_code NOT IN (
                        100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */
                    )
                    OR rs.retention_until_utc IS NULL
                    OR rs.retention_until_utc >= @p_cutoff_utc
                )
        )
)::TEXT, true);

/* Each candidate is locked through its state row, where the status and the deadline are read again, and then its
   own row. */
/* A row another transaction holds is skipped. The batch is one array, so both rows are sought by job id. */
SELECT FROM set_config('acta.purge_expired_jobs_ids', ARRAY(SELECT purge_expired_jobs_lock.job_id FROM (
    SELECT j.job_id
    FROM {{schema}}.jobs_state r
    JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE
        r.job_id = ANY (current_setting('acta.purge_expired_jobs_eligible')::BIGINT[])
        AND r.job_status_code IN (100 /* JobStatus.Succeeded */, 200 /* JobStatus.Failed */, 220 /* JobStatus.Cancelled */)
        AND r.retention_until_utc IS NOT NULL
        AND r.retention_until_utc < @p_cutoff_utc
        -- Lineage guard: parent_job_id carries no FK, so purging a parent whose children still exist would orphan their
        -- lineage. Only leaves delete; a fully-expired subtree drains bottom-up across successive batches.
        AND NOT EXISTS (SELECT 1 FROM {{schema}}.jobs c WHERE c.parent_job_id = j.job_id)
        -- A stopped recurring job stays while its definition is live: the next deploy would register its declaration as
        -- a new job and undo the cancel or failure. Retiring the definition lets it drain.
        AND NOT EXISTS (
            SELECT 1 FROM {{schema}}.schedules s
            JOIN {{schema}}.definitions d ON d.definition_id = j.definition_id
            WHERE s.job_id = j.job_id AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */)
    FOR UPDATE OF r, j SKIP LOCKED
) purge_expired_jobs_lock)::TEXT, true);

/* A job stays while an alert of it is undelivered: the failure it reports has reached nobody yet. */
SELECT FROM set_config('acta.purge_expired_jobs_ids', ARRAY(
    SELECT k.job_id
    FROM unnest(current_setting('acta.purge_expired_jobs_ids')::BIGINT[]) AS k (job_id)
    WHERE NOT EXISTS (
        SELECT 1 FROM {{schema}}.alerts a
        WHERE a.job_id = k.job_id
          AND a.delivery_status_code IN (10 /* AlertDeliveryStatus.Pending */, 20 /* AlertDeliveryStatus.Retrying */))
)::TEXT, true);

/* Each delete below seeks its rows by job id. */
/* It takes the batch as one array. */
DELETE FROM {{schema}}.tags
WHERE
    entity_code = 4 /* EntityKind.Job */
    AND entity_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[]);
/* The jobs' settled alerts go with them, so no alert outlives its job. */
/* Each alert row is locked before it goes, in id order, as every writer of an alert locks it
   (docs/sql-internals.md, "Alert lock order"). */
WITH purge_expired_jobs_alert_lock AS (
    SELECT a.alert_id
    FROM unnest(ARRAY(
        SELECT a.alert_id
        FROM {{schema}}.alerts a
        WHERE a.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[])
        ORDER BY a.alert_id
    )) AS k (alert_id)
    CROSS JOIN LATERAL (
        SELECT a.alert_id
        FROM {{schema}}.alerts a
        WHERE a.alert_id = k.alert_id
        FOR UPDATE OF a
    ) a
)
DELETE FROM {{schema}}.alerts a
USING purge_expired_jobs_alert_lock k
WHERE a.alert_id = k.alert_id AND a.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[]);
DELETE FROM {{schema}}.checkpoints c WHERE c.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[]);
DELETE FROM {{schema}}.steps s WHERE s.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[]);
DELETE FROM {{schema}}.schedules_state st
WHERE st.schedule_id IN (
    SELECT s.schedule_id FROM {{schema}}.schedules s WHERE s.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[])
);
DELETE FROM {{schema}}.schedules s WHERE s.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[]);
DELETE FROM {{schema}}.jobs_state r WHERE r.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[]);
DELETE FROM {{schema}}.jobs j WHERE j.job_id = ANY (current_setting('acta.purge_expired_jobs_ids')::BIGINT[]);

SELECT
    cardinality(current_setting('acta.purge_expired_jobs_ids')::BIGINT[])::INT4 AS deleted_count,
    l.retention_until_utc AS next_retention_utc,
    COALESCE(l.job_id, 0) AS next_job_id
FROM (SELECT 1) one
LEFT JOIN (
    SELECT k.retention_until_utc, k.job_id
    FROM json_to_recordset(current_setting('acta.purge_expired_jobs_candidates')::json) AS k (
        job_id BIGINT, retention_until_utc TIMESTAMPTZ
    )
    WHERE json_array_length(current_setting('acta.purge_expired_jobs_candidates')::json) = @p_batch_size
    ORDER BY k.retention_until_utc DESC, k.job_id DESC
    LIMIT 1
) l ON true;
