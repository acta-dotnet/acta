SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @out TABLE (hold_token UNIQUEIDENTIFIER);

    -- Optional execution fence: lock jobs_state before locks (unified lock order jobs_state -> locks).
    IF @p_execution_number IS NOT NULL
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state WITH (UPDLOCK, ROWLOCK)
            WHERE
                job_id = @p_job_id
                AND job_status_code = 50 /* JobStatus.Executing */
                AND execution_number = @p_execution_number
                AND leased_by_worker_id = @p_leased_by_worker_id
        )
        THROW 50012, 'ACTA:EXECUTION_FENCED:acquire_lock: the job is no longer executing this attempt.', 1;

    -- Point update, then insert on a miss. The primary key arbitrates new-key races;
    -- serializable gap locking would serialize unrelated locks in the same index gap.
    UPDATE {{schema}}.locks
    SET
        job_id = @p_job_id,
        expires_at_utc = DATEADD(SECOND, @p_lease_ttl_seconds, @now),
        hold_token = @p_hold_token
    OUTPUT INSERTED.hold_token INTO @out
    WHERE
        namespace_id = @p_namespace_id
        AND lock_kind_code = 10 /* LockKind.Lock */
        AND lock_key = @p_lock_key
        AND slot = 0
        AND expires_at_utc <= @now;

    IF @@ROWCOUNT = 0 AND NOT EXISTS (
        SELECT 1 FROM {{schema}}.locks
        WHERE
            namespace_id = @p_namespace_id
            AND lock_kind_code = 10 /* LockKind.Lock */
            AND lock_key = @p_lock_key
            AND slot = 0
    )
        BEGIN
            INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
            OUTPUT INSERTED.hold_token INTO @out
            VALUES (
                @p_namespace_id,
                10 /* LockKind.Lock */,
                @p_lock_key,
                0,
                @p_job_id,
                DATEADD(SECOND, @p_lease_ttl_seconds, @now),
                @p_hold_token
            );
        END;

    /* The fencing token is drawn once the row is held: a number drawn before a wait would be smaller than the one a
       holder that came and went meanwhile was given. */
    /* SQL Server draws it from the ledger's sequence. */
    SELECT hold_token, NEXT VALUE FOR {{schema}}.locks_fence_seq AS fencing_token FROM @out;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;

    -- A duplicate-key loser acquired nothing. XACT_ABORT requires rollback before returning
    -- that ordinary miss; an outer transaction's owner must handle its own aborted transaction.
    IF @entry_trancount = 0 AND ERROR_NUMBER() IN (2627, 2601)
        SELECT CAST(NULL AS UNIQUEIDENTIFIER) AS hold_token, CAST(NULL AS BIGINT) AS fencing_token WHERE 1 = 0;
    ELSE
        THROW;
END CATCH;
