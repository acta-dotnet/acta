-- GCRA that caps starts; the full contract is on Locks.ReserveRateAsync. The booking state hands each new job
-- the next free turn, and the start state allows a start once now reaches it less the lookback. A due job the
-- start state refuses keeps its turn row, moved to the instant the start state next allows.

/* The calls on one meter are serialized to the commit, and what a call books is always persisted before it
   admits anything. */
/* On PostgreSQL and YugabyteDB an existing meter row is locked via FOR UPDATE (avoiding a no-op dead tuple per
   request), with create-or-lock only when it is absent; CockroachDB uses the single-statement create-or-lock so
   its snapshot refreshes across the lock wait and the expiry sweep can never delete the meter mid-booking. */

CREATE OR REPLACE FUNCTION {{schema}}.reserve_rate(
    p_namespace_id INT4,
    p_lock_key VARCHAR,
    p_job_id BIGINT,
    p_rate_interval_ms INT4,
    p_rate_burst INT4,
    p_grace_seconds INT4,
    p_hold_token UUID
)
RETURNS TABLE (resume_at_utc TIMESTAMPTZ, admitted BOOLEAN, wait_ms BIGINT)
LANGUAGE plpgsql
AS $$
DECLARE
    v_now TIMESTAMPTZ;
    v_interval INTERVAL := p_rate_interval_ms * INTERVAL '1 millisecond';
    -- The lookback is how far behind now an idle meter is allowed to be, which is what hands out the burst: one
    -- interval short of a whole period, so the burst-th request lands on now and the next one waits.
    v_lookback INTERVAL := (p_rate_burst - 1) * (p_rate_interval_ms * INTERVAL '1 millisecond');
    v_grace INTERVAL := p_grace_seconds * INTERVAL '1 second';
    v_booked TIMESTAMPTZ;
    v_next_start TIMESTAMPTZ;
    v_turn TIMESTAMPTZ;
    v_has_turn BOOLEAN;
    v_write_turn BOOLEAN := FALSE;
    v_moved BOOLEAN := FALSE;
    v_started BOOLEAN := FALSE;
    v_charged INT4;
BEGIN
    -- The booking state stores the next free turn plus the lookback, so the row's expiry is when an idle meter's
    -- bookings stop saying anything a missing one's would not. A missing meter starts both states at now.

    -- PostgreSQL and YugabyteDB lock an existing meter via FOR UPDATE first and create-or-lock only when it is
    -- absent; CockroachDB takes the single-statement upsert, which refreshes its snapshot.
    IF current_setting('crdb_version', true) IS NULL THEN
        SELECT l.expires_at_utc, l.next_start_at_utc
        INTO v_booked, v_next_start
        FROM {{schema}}.locks l
        WHERE
            l.namespace_id = p_namespace_id
            AND l.lock_kind_code = 30 /* LockKind.Rate */
            AND l.lock_key = p_lock_key
            AND l.slot = 0
        FOR UPDATE;
    END IF;

    IF v_booked IS NULL THEN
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
        VALUES (
            p_namespace_id,
            30 /* LockKind.Rate */,
            p_lock_key,
            0,
            p_job_id,
            to_timestamp(0),
            p_hold_token,
            to_timestamp(0)
        )
        ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE SET lock_key = EXCLUDED.lock_key
        RETURNING locks.expires_at_utc AS meter_booked_at, locks.next_start_at_utc AS meter_next_start_at
        INTO v_booked, v_next_start;
    END IF;

    /* The clock is read once the meter is locked, never when the call began: judged against a stale instant, every
       call a convoy on this meter delayed would be admitted together the moment the lock freed. */
    /* PostgreSQL reads the wall clock, since now() answers the transaction's start. A meter this call created holds
       the epoch in both instants, which every step below reads as long past. */
    v_now := clock_timestamp();

    /* The job's turn is read under its row's lock, so a sweep holding it is waited out and then seen. */
    /* CockroachDB needs a locking write to see commits after the function's snapshot began; PostgreSQL and
       YugabyteDB read each statement afresh with FOR UPDATE and no dead tuple. */
    IF current_setting('crdb_version', true) IS NOT NULL THEN
        UPDATE {{schema}}.locks t
        SET job_id = t.job_id
        WHERE
            t.namespace_id = p_namespace_id
            AND t.lock_kind_code = 40 /* LockKind.Turn */
            AND t.lock_key = p_lock_key
            AND t.slot = p_job_id
        RETURNING t.expires_at_utc - v_grace AS booked_turn INTO v_turn;
    ELSE
        SELECT t.expires_at_utc - v_grace
        INTO v_turn
        FROM {{schema}}.locks t
        WHERE
            t.namespace_id = p_namespace_id
            AND t.lock_kind_code = 40 /* LockKind.Turn */
            AND t.lock_key = p_lock_key
            AND t.slot = p_job_id
        FOR UPDATE;
    END IF;
    v_has_turn := v_turn IS NOT NULL;

    IF NOT v_has_turn THEN
        -- A new job takes the next free turn from the booking state, which moves one interval on.
        v_booked := GREATEST(v_booked, v_now);
        v_turn := v_booked - v_lookback;
        v_booked := v_booked + v_interval;
        v_moved := TRUE;
        v_write_turn := TRUE;
    END IF;

    IF v_turn <= v_now THEN
        IF v_now >= v_next_start - v_lookback THEN
            v_next_start := GREATEST(v_next_start, v_now) + v_interval;
            v_started := TRUE;
            v_moved := TRUE;
        ELSE
            -- Refused at the start: the turn moves to the instant the start state next allows, and the booking state stays
            -- where it is.
            v_turn := v_next_start - v_lookback;
            v_write_turn := TRUE;
        END IF;
    END IF;

    -- The meter moves when a new job took a turn or a start was taken, and stays put for an early job and for a
    -- refusal.
    IF v_moved THEN
        UPDATE {{schema}}.locks
        SET
            job_id = p_job_id,
            expires_at_utc = v_booked,
            hold_token = p_hold_token,
            next_start_at_utc = v_next_start
        WHERE
            namespace_id = p_namespace_id
            AND lock_kind_code = 30 /* LockKind.Rate */
            AND lock_key = p_lock_key
            AND slot = 0
        RETURNING 1 INTO v_charged;

        -- The row lock has been held since the FOR UPDATE or create-or-lock above, so this can never miss; if it ever
        -- did, admitting without a persisted charge would be worse than failing the call.
        IF v_charged IS NULL THEN
            RAISE EXCEPTION 'reserve_rate: meter % vanished while its row lock was held', p_lock_key;
        END IF;
    END IF;

    IF v_started THEN
        -- A started job's turn is spent.
        IF v_has_turn THEN
            DELETE FROM {{schema}}.locks
            WHERE
                namespace_id = p_namespace_id
                AND lock_kind_code = 40 /* LockKind.Turn */
                AND lock_key = p_lock_key
                AND slot = p_job_id;
        END IF;

        RETURN QUERY SELECT v_now, TRUE, 0::BIGINT;
        RETURN;
    END IF;

    -- A job that waits holds its turn: a new job's, or a due one moved by a refusal. An early job's row is already
    -- right. The row expires a grace after its turn rather than on it, so the sweep never takes a turn a live job is
    -- still coming back for.
    IF v_write_turn THEN
        INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
        VALUES (p_namespace_id, 40 /* LockKind.Turn */, p_lock_key, p_job_id, p_job_id, v_turn + v_grace, p_hold_token)
        ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE SET
            job_id = EXCLUDED.job_id,
            expires_at_utc = EXCLUDED.expires_at_utc,
            hold_token = EXCLUDED.hold_token;
    END IF;

    -- The wait is measured on this clock so the caller never subtracts a host reading from a database one.
    RETURN QUERY SELECT v_turn, FALSE, CEIL(EXTRACT(EPOCH FROM (v_turn - v_now)) * 1000)::BIGINT;
END;
$$;
