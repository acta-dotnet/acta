-- GCRA that caps starts; the full contract is on Locks.ReserveRateAsync. The booking state hands each new job
-- the next free turn, and the start state allows a start once now reaches it less the lookback. A due job the
-- start state refuses keeps its turn row, moved to the instant the start state next allows.

/* The calls on one meter are serialized to the commit, and what a call books is always persisted before it
   admits anything. */
/* SQLite runs the batch inside the session's immediate write transaction, its single writer, so every statement
   here sees one serialized meter without a row hint or a separate create-or-lock step, and the sweep (its own
   whole-batch transaction) cannot interleave. */
DROP TABLE IF EXISTS temp._rate_now;
DROP TABLE IF EXISTS temp._rate_step;

/* The clock is read once the meter is locked, never when the call began: judged against a stale instant, every
   call a convoy on this meter delayed would be admitted together the moment the lock freed. */
/* SQLite holds the write transaction from the call's first statement, so one reading up front serves every
   comparison and every instant written below. */
/* The lookback is how far behind now an idle meter is allowed to be, which is what hands out the burst: one
   interval short of a whole period, so the burst-th request lands on now and the next one waits. */
CREATE TEMP TABLE _rate_now AS
SELECT
    {{now}} AS now_ms,
    (@p_rate_burst - 1) * @p_rate_interval_ms AS lookback_ms;

-- The booking state stores the next free turn plus the lookback, so the row's expiry is when an idle meter's
-- bookings stop saying anything a missing one's would not. A missing meter starts both states at now.
INSERT INTO {{schema}}.locks (
    namespace_id,
    lock_kind_code,
    lock_key,
    slot,
    job_id,
    expires_at_utc,
    hold_token,
    next_start_at_utc
)
SELECT
    @p_namespace_id,
    30 /* LockKind.Rate */,
    @p_lock_key,
    0,
    @p_job_id,
    n.now_ms,
    @p_hold_token,
    n.now_ms
FROM temp._rate_now n
WHERE NOT EXISTS (
    SELECT 1
    FROM {{schema}}.locks b
    WHERE
        b.namespace_id = @p_namespace_id
        AND b.lock_kind_code = 30 /* LockKind.Rate */
        AND b.lock_key = @p_lock_key
        AND b.slot = 0);

/* SQLite makes one decision for the whole batch, under its one writer. A job with a turn row keeps that turn. */
/* A new job takes the next free turn from the booking state, which moves one interval on. */
/* Refused at the start: the turn moves to the instant the start state next allows, and the booking state stays
   where it is. */
CREATE TEMP TABLE _rate_step AS
SELECT
    d.now_ms,
    d.booked,
    d.next_start,
    d.has_turn,
    d.turn,
    d.turn <= d.now_ms AND d.now_ms >= d.next_start - d.lookback_ms AS started,
    CASE
        WHEN d.turn <= d.now_ms AND d.now_ms < d.next_start - d.lookback_ms THEN d.next_start - d.lookback_ms
        ELSE d.turn
    END AS resume_at
FROM (
    SELECT
        m.now_ms,
        m.lookback_ms,
        m.next_start,
        m.booked_turn IS NOT NULL AS has_turn,
        CASE
            WHEN m.booked_turn IS NOT NULL THEN m.booked
            ELSE MAX(m.booked, m.now_ms) + @p_rate_interval_ms
        END AS booked,
        COALESCE(m.booked_turn, MAX(m.booked, m.now_ms) - m.lookback_ms) AS turn
    FROM (
        SELECT
            n.now_ms,
            n.lookback_ms,
            b.expires_at_utc AS booked,
            b.next_start_at_utc AS next_start,
            (SELECT t.expires_at_utc - @p_grace_seconds * 1000
                FROM {{schema}}.locks t
                WHERE
                    t.namespace_id = @p_namespace_id
                    AND t.lock_kind_code = 40 /* LockKind.Turn */
                    AND t.lock_key = @p_lock_key
                    AND t.slot = @p_job_id) AS booked_turn
        FROM temp._rate_now n
        INNER JOIN {{schema}}.locks b
            ON
                b.namespace_id = @p_namespace_id
                AND b.lock_kind_code = 30 /* LockKind.Rate */
                AND b.lock_key = @p_lock_key
                AND b.slot = 0
    ) m
) d;

-- The meter moves when a new job took a turn or a start was taken, and stays put for an early job and for a
-- refusal.
UPDATE {{schema}}.locks
SET
    job_id = @p_job_id,
    expires_at_utc = (SELECT s.booked FROM temp._rate_step s),
    hold_token = @p_hold_token,
    next_start_at_utc = (
        SELECT CASE WHEN s.started THEN MAX(s.next_start, s.now_ms) + @p_rate_interval_ms ELSE s.next_start END
        FROM temp._rate_step s
    )
WHERE
    namespace_id = @p_namespace_id
    AND lock_kind_code = 30 /* LockKind.Rate */
    AND lock_key = @p_lock_key
    AND slot = 0
    AND (SELECT NOT s.has_turn OR s.started FROM temp._rate_step s);

-- A started job's turn is spent.
DELETE FROM {{schema}}.locks
WHERE
    namespace_id = @p_namespace_id
    AND lock_kind_code = 40 /* LockKind.Turn */
    AND lock_key = @p_lock_key
    AND slot = @p_job_id
    AND (SELECT s.started FROM temp._rate_step s);

-- A job that waits holds its turn: a new job's, or a due one moved by a refusal. An early job's row is already
-- right. The row expires a grace after its turn rather than on it, so the sweep never takes a turn a live job is
-- still coming back for.
INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
SELECT
    @p_namespace_id,
    40 /* LockKind.Turn */,
    @p_lock_key,
    @p_job_id,
    @p_job_id,
    s.resume_at + @p_grace_seconds * 1000,
    @p_hold_token
FROM temp._rate_step s
WHERE
    NOT s.started
    AND (NOT s.has_turn OR s.turn <= s.now_ms)
ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE
SET
    job_id = excluded.job_id,
    expires_at_utc = excluded.expires_at_utc,
    hold_token = excluded.hold_token;

/* An admitted job answers the instant of its start, a waiting one its turn. */
/* The wait is measured on this clock so the caller never subtracts a host reading from a database one. */
SELECT
    CASE WHEN s.started THEN s.now_ms ELSE s.resume_at END AS resume_at_utc,
    CASE WHEN s.started THEN 1 ELSE 0 END AS admitted,
    CASE WHEN s.started THEN 0 ELSE s.resume_at - s.now_ms END AS wait_ms
FROM temp._rate_step s;
