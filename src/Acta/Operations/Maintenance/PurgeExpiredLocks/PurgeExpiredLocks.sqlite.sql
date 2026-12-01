-- SQLite owns one immediate transaction for the file. A meter goes only once its start state is behind the cutoff
-- too; the start state is set on a meter alone.
DROP TABLE IF EXISTS temp._purge_locks;

CREATE TEMP TABLE _purge_locks AS
SELECT namespace_id, lock_kind_code, lock_key, slot
FROM {{schema}}.locks
WHERE
    expires_at_utc <= @p_cutoff_utc
    AND (next_start_at_utc IS NULL OR next_start_at_utc <= @p_cutoff_utc)
ORDER BY expires_at_utc
LIMIT @p_batch_size;

DELETE FROM {{schema}}.locks
WHERE (namespace_id, lock_kind_code, lock_key, slot) IN (
    SELECT p.namespace_id, p.lock_kind_code, p.lock_key, p.slot
    FROM temp._purge_locks p
);

SELECT COUNT(*) AS deleted_count FROM temp._purge_locks;
