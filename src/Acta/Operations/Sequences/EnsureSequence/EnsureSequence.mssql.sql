SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @last_value BIGINT;

    -- On SQL Server two first calls for one name would both miss the row and both insert it, so the name's own lock comes
    -- first, the one a take holds (docs/sql-internals.md, "Step, checkpoint and rate locks").
    DECLARE @sequence_lock NVARCHAR(255) = CONCAT(N'{{schema}}.sequence:', @p_sequence_name);
    DECLARE @sequence_lock_result INT;
    -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
    EXEC @sequence_lock_result = sp_getapplock @sequence_lock, 'Exclusive', 'Transaction', -1;
    IF @sequence_lock_result < 0
        THROW 51205, 'ACTA:SEQUENCE_LOCK:The sequence lock was not granted (deadlock victim or cancelled).', 1;

    /* The row is the counter. A sequence that does not exist is stored at the floor and one below it is raised to it; one
       at or above it keeps its number, so a floor never lowers a sequence. The transaction keeps the row's lock to its end,
       so a take of that name waits and adds to what this left. */
    -- SQL Server 2019 has no GREATEST, so CASE picks the larger of the two.
    UPDATE {{schema}}.sequences
    SET @last_value = last_value = CASE WHEN last_value < @p_last_value THEN @p_last_value ELSE last_value END
    WHERE sequence_name = @p_sequence_name;

    IF @@ROWCOUNT = 0
        BEGIN
            SET @last_value = @p_last_value;
            INSERT INTO {{schema}}.sequences (sequence_name, last_value)
            VALUES (@p_sequence_name, @last_value);
        END;

    SELECT @last_value AS last_value;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
