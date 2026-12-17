/* The lowest-numbered free slot: one with no row, or one whose hold expired. */
/* The insert steals an expired row in place. */
/* The primary key arbitrates two racers on one slot, and the loser's ON CONFLICT guard fails to no row, so the
   free slot comes back null. */
WITH free AS (
    SELECT s.i
    FROM generate_series(0, @p_slot_count - 1) AS s(i)
    WHERE NOT EXISTS (
        SELECT 1
        FROM {{schema}}.locks held
        WHERE
            held.namespace_id = @p_namespace_id
            AND held.lock_kind_code = 20 /* LockKind.Concurrency */
            AND held.lock_key = @p_lock_key
            AND held.slot = s.i
            AND held.expires_at_utc > now()
    )
    ORDER BY s.i
    LIMIT 1
),
taken AS (
    INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
    SELECT
        @p_namespace_id,
        20 /* LockKind.Concurrency */,
        @p_lock_key,
        free.i,
        @p_job_id,
        now() + (@p_lease_ttl_seconds * INTERVAL '1 second'),
        @p_hold_token
    FROM free
    ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE SET
        job_id = EXCLUDED.job_id,
        expires_at_utc = EXCLUDED.expires_at_utc,
        hold_token = EXCLUDED.hold_token
    WHERE locks.expires_at_utc <= now()
    RETURNING locks.slot
)
SELECT (SELECT taken.slot FROM taken) AS slot
FROM free;
