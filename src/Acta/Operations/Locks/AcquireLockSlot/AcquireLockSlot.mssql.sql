SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @out TABLE (slot BIGINT);
    DECLARE @slot BIGINT;

    /* The lowest-numbered free slot: one with no row, or one whose hold expired. */
    /* MAXRECURSION 0 because the limit reaches 1024, well past the default recursion ceiling of 100. Each slot is a
       seek of its own key: a scan would wait on every namespace's held rows (docs/sql-internals.md, "Locking reads
       seek"). */
    WITH slots (i) AS (
        SELECT 0
        UNION ALL
        SELECT i + 1 FROM slots WHERE i + 1 < @p_slot_count
    )
    SELECT TOP (1) @slot = slots.i
    FROM slots
    WHERE NOT EXISTS (
        SELECT 1
        FROM {{schema}}.locks held WITH (FORCESEEK (pk_locks (namespace_id, lock_kind_code, lock_key, slot)))
        WHERE
            held.namespace_id = @p_namespace_id
            AND held.lock_kind_code = 20 /* LockKind.Concurrency */
            AND held.lock_key = @p_lock_key
            AND held.slot = slots.i
            AND held.expires_at_utc > @now
    )
    ORDER BY slots.i
    OPTION (MAXRECURSION 0);

    -- Point update, then insert on a miss, exactly as acquire_lock does: the primary key
    -- arbitrates new-key races, and serializable gap locking would serialize unrelated slots.
    IF @slot IS NOT NULL
        BEGIN
            UPDATE {{schema}}.locks
            SET
                job_id = @p_job_id,
                expires_at_utc = DATEADD(SECOND, @p_lease_ttl_seconds, @now),
                hold_token = @p_hold_token
            OUTPUT INSERTED.slot INTO @out
            WHERE
                namespace_id = @p_namespace_id
                AND lock_kind_code = 20 /* LockKind.Concurrency */
                AND lock_key = @p_lock_key
                AND slot = @slot
                AND expires_at_utc <= @now;

            IF @@ROWCOUNT = 0 AND NOT EXISTS (
                SELECT 1 FROM {{schema}}.locks
                WHERE
                    namespace_id = @p_namespace_id
                    AND lock_kind_code = 20 /* LockKind.Concurrency */
                    AND lock_key = @p_lock_key
                    AND slot = @slot
            )
                BEGIN
                    INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
                    OUTPUT INSERTED.slot INTO @out
                    VALUES (
                        @p_namespace_id,
                        20 /* LockKind.Concurrency */,
                        @p_lock_key,
                        @slot,
                        @p_job_id,
                        DATEADD(SECOND, @p_lease_ttl_seconds, @now),
                        @p_hold_token
                    );
                END;
        END;

    -- A slot found free but not taken is one a racer took first, and it comes back null.
    SELECT (SELECT slot FROM @out) AS slot WHERE @slot IS NOT NULL;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;

    -- A duplicate-key loser raced another admission onto the same slot and acquired nothing, which it
    -- answers as any lost race does. XACT_ABORT requires rollback before returning it.
    IF @entry_trancount = 0 AND ERROR_NUMBER() IN (2627, 2601)
        SELECT CAST(NULL AS BIGINT) AS slot;
    ELSE
        THROW;
END CATCH;
