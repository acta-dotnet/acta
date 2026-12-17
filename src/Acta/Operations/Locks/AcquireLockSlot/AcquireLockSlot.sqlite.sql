/* The lowest-numbered free slot: one with no row, or one whose hold expired. */
/* The insert steals an expired row in place. */
/* SQLite runs one writer at a time, so no racer can take the free slot this statement found: it comes back
   taken, or no row does when every slot is held. */
WITH RECURSIVE slots (i) AS (
    SELECT 0
    UNION ALL
    SELECT i + 1 FROM slots WHERE i + 1 < @p_slot_count
),
free AS (
    SELECT s.i
    FROM slots s
    WHERE NOT EXISTS (
        SELECT 1
        FROM {{schema}}.locks held
        WHERE
            held.namespace_id = @p_namespace_id
            AND held.lock_kind_code = 20 /* LockKind.Concurrency */
            AND held.lock_key = @p_lock_key
            AND held.slot = s.i
            AND held.expires_at_utc > {{now}}
    )
    ORDER BY s.i
    LIMIT 1
)
INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
SELECT
    @p_namespace_id,
    20 /* LockKind.Concurrency */,
    @p_lock_key,
    free.i,
    @p_job_id,
    {{now}} + (@p_lease_ttl_seconds) * 1000,
    @p_hold_token
FROM free
WHERE true
ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE
SET
    job_id = excluded.job_id,
    expires_at_utc = excluded.expires_at_utc,
    hold_token = excluded.hold_token
WHERE {{schema}}_locks.expires_at_utc <= {{now}}
RETURNING slot;
