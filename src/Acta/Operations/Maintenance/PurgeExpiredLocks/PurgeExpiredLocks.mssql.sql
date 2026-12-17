SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @lock_del TABLE (
        namespace_id INT NOT NULL,
        lock_kind_code TINYINT NOT NULL,
        lock_key NVARCHAR(128) COLLATE Latin1_General_100_BIN2_UTF8 NOT NULL,
        slot BIGINT NOT NULL
    );
    DECLARE @rows INT;

    /* A meter goes only once its start state is behind the cutoff too; the start state is set on a meter alone. */
    /* The batch is staged without holding locks, then the delete seeks each row by clustered key, first as every
       lock writer does, skipping a row a writer holds and re-checking its instants. Taking the expiry index key
       first deadlocks against reserve_rate moving a meter's expiry. */
    INSERT INTO @lock_del (namespace_id, lock_kind_code, lock_key, slot)
    SELECT TOP (@p_batch_size) namespace_id, lock_kind_code, lock_key, slot
    FROM {{schema}}.locks WITH (READPAST)
    WHERE
        expires_at_utc <= @p_cutoff_utc
        AND (next_start_at_utc IS NULL OR next_start_at_utc <= @p_cutoff_utc)
    ORDER BY expires_at_utc;
    DELETE t
    FROM {{schema}}.locks t WITH (UPDLOCK, ROWLOCK, READPAST, FORCESEEK (pk_locks (namespace_id, lock_kind_code, lock_key, slot)))
    INNER JOIN @lock_del d
        ON
            d.namespace_id = t.namespace_id
            AND d.lock_kind_code = t.lock_kind_code
            AND d.lock_key = t.lock_key
            AND d.slot = t.slot
    WHERE
        t.expires_at_utc <= @p_cutoff_utc
        AND (t.next_start_at_utc IS NULL OR t.next_start_at_utc <= @p_cutoff_utc);
    SET @rows = @@ROWCOUNT;

    SELECT @rows AS deleted_count;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
