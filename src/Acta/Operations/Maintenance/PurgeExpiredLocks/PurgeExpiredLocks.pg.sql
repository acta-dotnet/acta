-- Staged first, materialized, so the locking read runs once: a SKIP LOCKED read run again per row would lock a
-- different row each probe and delete past the batch size. A meter goes only once its start state is behind the
-- cutoff too; the start state is set on a meter alone.
WITH lock_del AS MATERIALIZED (
    SELECT namespace_id, lock_kind_code, lock_key, slot
    FROM {{schema}}.locks
    WHERE
        expires_at_utc <= @p_cutoff_utc
        AND (next_start_at_utc IS NULL OR next_start_at_utc <= @p_cutoff_utc)
    ORDER BY expires_at_utc
    LIMIT @p_batch_size
    FOR UPDATE SKIP LOCKED
),
deleted AS (
    DELETE FROM {{schema}}.locks t
    USING lock_del d
    WHERE
        t.namespace_id = d.namespace_id
        AND t.lock_kind_code = d.lock_kind_code
        AND t.lock_key = d.lock_key
        AND t.slot = d.slot
    RETURNING 1
)
SELECT count(*)::INT4 AS deleted_count FROM deleted;
