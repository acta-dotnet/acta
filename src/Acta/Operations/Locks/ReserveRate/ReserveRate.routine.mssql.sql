-- GCRA that caps starts; the full contract is on Locks.ReserveRateAsync. The booking state hands each new job
-- the next free turn, and the start state allows a start once now reaches it less the lookback. A due job the
-- start state refuses keeps its turn row, moved to the instant the start state next allows.

/* The calls on one meter are serialized to the commit, and what a call books is always persisted before it
   admits anything. */
/* SQL Server takes the meter's own lock (docs/sql-internals.md, "Step, checkpoint and rate locks"); a range lock
   on a meter not yet stored would hold the gap the neighbouring meters fall in. */
/* The meter row and the job's turn row stay locked to the commit once read or inserted, so the sweep's READPAST
   delete skips them rather than races them. */


CREATE OR ALTER PROCEDURE {{schema}}.reserve_rate
    @p_namespace_id INT,
    @p_lock_key NVARCHAR(128),
    @p_job_id BIGINT,
    @p_rate_interval_ms INT,
    @p_rate_burst INT,
    @p_grace_seconds INT,
    @p_hold_token UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        -- SQL Server judges everything at the column's precision: a 7-digit reading rounds when it is stored, so a meter
        -- read back can sit half a millisecond ahead of an unrounded now and refuse a burst's last job. PostgreSQL and
        -- SQLite keep one precision in both places by construction.
        DECLARE @now DATETIME2(3);
        -- The lookback is how far behind now an idle meter is allowed to be, which is what hands out the burst: one
        -- interval short of a whole period, so the burst-th request lands on now and the next one waits.
        DECLARE @lookback_ms INT = (@p_rate_burst - 1) * @p_rate_interval_ms;
        DECLARE @booked DATETIME2(3);
        DECLARE @next_start DATETIME2(3);
        DECLARE @turn DATETIME2(3);
        DECLARE @has_turn BIT = 0;
        DECLARE @write_turn BIT = 0;
        DECLARE @moved BIT = 0;
        DECLARE @started BIT = 0;

        -- The meter's lock is held for the rest of the call, so every decision is made against one serialized meter and
        -- no instant is ever handed to two jobs. Schema, namespace id and a 128-character name fit the resource whole.
        DECLARE @meter_lock NVARCHAR(255) = CONCAT(N'{{schema}}.rate:', @p_namespace_id, N':', @p_lock_key);
        DECLARE @meter_lock_result INT;
        -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
        EXEC @meter_lock_result = sp_getapplock @meter_lock, 'Exclusive', 'Transaction', -1;
        IF @meter_lock_result < 0
            THROW 51205, 'ACTA:RATE_LOCK:The rate meter lock was not granted (deadlock victim or cancelled).', 1;

        SELECT @booked = b.expires_at_utc, @next_start = b.next_start_at_utc
        FROM {{schema}}.locks AS b WITH (UPDLOCK)
        WHERE
            b.namespace_id = @p_namespace_id
            AND b.lock_kind_code = 30 /* LockKind.Rate */
            AND b.lock_key = @p_lock_key
            AND b.slot = 0;

        -- The clock is read once the meter is locked, never when the call began: judged against a stale instant, every
        -- call a convoy on this meter delayed would be admitted together the moment the lock freed.
        SET @now = SYSUTCDATETIME();

        -- The booking state stores the next free turn plus the lookback, so the row's expiry is when an idle meter's
        -- bookings stop saying anything a missing one's would not. A missing meter starts both states at now.
        IF @booked IS NULL
            BEGIN
                SET @booked = @now;
                SET @next_start = @now;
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
                    @p_namespace_id,
                    30 /* LockKind.Rate */,
                    @p_lock_key,
                    0,
                    @p_job_id,
                    @now,
                    @p_hold_token,
                    @now
                );
            END;

        -- The job's turn is read under its row's lock, so a sweep holding it is waited out and then seen.
        SELECT @turn = DATEADD(SECOND, -@p_grace_seconds, t.expires_at_utc), @has_turn = 1
        FROM {{schema}}.locks AS t WITH (UPDLOCK)
        WHERE
            t.namespace_id = @p_namespace_id
            AND t.lock_kind_code = 40 /* LockKind.Turn */
            AND t.lock_key = @p_lock_key
            AND t.slot = @p_job_id;

        IF @has_turn = 0
            BEGIN
                -- A new job takes the next free turn from the booking state, which moves one interval on.
                IF @booked < @now
                    SET @booked = @now;
                SET @turn = DATEADD(MILLISECOND, -@lookback_ms, @booked);
                SET @booked = DATEADD(MILLISECOND, @p_rate_interval_ms, @booked);
                SET @moved = 1;
                SET @write_turn = 1;
            END;

        IF @turn <= @now
            BEGIN
                IF @now >= DATEADD(MILLISECOND, -@lookback_ms, @next_start)
                    BEGIN
                        IF @next_start < @now
                            SET @next_start = @now;
                        SET @next_start = DATEADD(MILLISECOND, @p_rate_interval_ms, @next_start);
                        SET @started = 1;
                        SET @moved = 1;
                    END
                ELSE
                    BEGIN
                        -- Refused at the start: the turn moves to the instant the start state next allows, and the booking state stays
                        -- where it is.
                        SET @turn = DATEADD(MILLISECOND, -@lookback_ms, @next_start);
                        SET @write_turn = 1;
                    END;
            END;

        -- The meter moves when a new job took a turn or a start was taken, and stays put for an early job and for a
        -- refusal.
        IF @moved = 1
            UPDATE {{schema}}.locks
            SET
                job_id = @p_job_id,
                expires_at_utc = @booked,
                hold_token = @p_hold_token,
                next_start_at_utc = @next_start
            WHERE
                namespace_id = @p_namespace_id
                AND lock_kind_code = 30 /* LockKind.Rate */
                AND lock_key = @p_lock_key
                AND slot = 0;

        IF @started = 1
            BEGIN
                -- A started job's turn is spent.
                IF @has_turn = 1
                    DELETE FROM {{schema}}.locks
                    WHERE
                        namespace_id = @p_namespace_id
                        AND lock_kind_code = 40 /* LockKind.Turn */
                        AND lock_key = @p_lock_key
                        AND slot = @p_job_id;

                SELECT @now AS resume_at_utc, CAST(1 AS INT) AS admitted, CAST(0 AS BIGINT) AS wait_ms;
            END
        ELSE
            BEGIN
                -- A job that waits holds its turn: a new job's, or a due one moved by a refusal. An early job's row is already
                -- right. The row expires a grace after its turn rather than on it, so the sweep never takes a turn a live job is
                -- still coming back for.
                IF @write_turn = 1
                    BEGIN
                        UPDATE {{schema}}.locks
                        SET
                            job_id = @p_job_id,
                            expires_at_utc = DATEADD(SECOND, @p_grace_seconds, @turn),
                            hold_token = @p_hold_token
                        WHERE
                            namespace_id = @p_namespace_id
                            AND lock_kind_code = 40 /* LockKind.Turn */
                            AND lock_key = @p_lock_key
                            AND slot = @p_job_id;

                        IF @@ROWCOUNT = 0
                            INSERT INTO {{schema}}.locks (
                                namespace_id,
                                lock_kind_code,
                                lock_key,
                                slot,
                                job_id,
                                expires_at_utc,
                                hold_token
                            )
                            VALUES (
                                @p_namespace_id,
                                40 /* LockKind.Turn */,
                                @p_lock_key,
                                @p_job_id,
                                @p_job_id,
                                DATEADD(SECOND, @p_grace_seconds, @turn),
                                @p_hold_token
                            );
                    END;

                -- The wait is measured on this clock so the caller never subtracts a host reading from a database one.
                SELECT @turn AS resume_at_utc, CAST(0 AS INT) AS admitted, DATEDIFF_BIG(MILLISECOND, @now, @turn) AS wait_ms;
            END;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;

        THROW;
    END CATCH;
END;
