-- Optional execution fence: lock jobs_state before locks (unified lock order jobs_state -> locks).
SELECT FROM set_config(
    'acta.acquire_lock_fenced',
    CASE
        WHEN @p_execution_number::BIGINT IS NOT NULL
            AND NOT EXISTS (
                SELECT 1
                FROM (
                    SELECT r.job_id
                    FROM {{schema}}.jobs_state r
                    WHERE
                        r.job_id = @p_job_id
                        AND r.job_status_code = 50 /* JobStatus.Executing */
                        AND r.execution_number = @p_execution_number
                        AND r.leased_by_worker_id IS NOT DISTINCT FROM @p_leased_by_worker_id
                    FOR SHARE
                ) owner_lock
            )
            THEN '1'
        ELSE ''
    END,
    true
);

DO $$
BEGIN
    IF current_setting('acta.acquire_lock_fenced') = '1' THEN
        RAISE EXCEPTION 'ACTA:EXECUTION_FENCED:acquire_lock: the job is no longer executing this attempt.' USING ERRCODE = 'P0001';
    END IF;
END
$$;

/* The fencing token is drawn once the row is held: a number drawn before a wait would be smaller than the one a
   holder that came and went meanwhile was given. */
/* PostgreSQL and CockroachDB draw it from the ledger's sequence. YugabyteDB hands a sequence's numbers out in blocks
   per connection, so it counts in the sequence's row of the sequences table. */
/* now() is the transaction's start. */
WITH taken AS (
    INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
    VALUES (
        @p_namespace_id,
        10 /* LockKind.Lock */,
        @p_lock_key,
        0,
        @p_job_id,
        now() + (@p_lease_ttl_seconds * INTERVAL '1 second'),
        @p_hold_token
    )
    ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE SET
        job_id = EXCLUDED.job_id,
        expires_at_utc = EXCLUDED.expires_at_utc,
        hold_token = EXCLUDED.hold_token
    WHERE locks.expires_at_utc <= now()
    RETURNING hold_token
),

counted AS (
    INSERT INTO {{schema}}.sequences AS s (sequence_name, last_value)
    SELECT 'locks_fence_seq', 1
    FROM taken
    WHERE current_setting('server_version') LIKE '%-YB-%'
    ON CONFLICT (sequence_name) DO UPDATE SET last_value = s.last_value + 1
    RETURNING s.last_value
)

SELECT
    t.hold_token,
    COALESCE((SELECT c.last_value FROM counted c), nextval('{{schema}}.locks_fence_seq')) AS fencing_token
FROM taken t;
