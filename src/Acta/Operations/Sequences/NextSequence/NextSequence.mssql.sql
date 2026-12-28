SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @last_value BIGINT;

    -- On SQL Server two first takes of one name would both miss the row and both insert it, so the name's own lock comes
    -- first (docs/sql-internals.md, "Step, checkpoint and rate locks").
    DECLARE @sequence_lock NVARCHAR(255) = CONCAT(N'{{schema}}.sequence:', @p_sequence_name);
    DECLARE @sequence_lock_result INT;
    -- sp_getapplock's arguments are positional: resource, mode, owner, timeout (-1 waits like any lock).
    EXEC @sequence_lock_result = sp_getapplock @sequence_lock, 'Exclusive', 'Transaction', -1;
    IF @sequence_lock_result < 0
        THROW 51205, 'ACTA:SEQUENCE_LOCK:The sequence lock was not granted (deadlock victim or cancelled).', 1;

    /* The row is the counter. The first take of a name stores it at 1 and every later one adds one, and the transaction
       keeps the row's lock to its end, so the next take of that name waits and reads what was committed. */
    -- A counter that stands at the largest number adds no more and answers no row, which the handler refuses.
    UPDATE {{schema}}.sequences
    SET @last_value = last_value = last_value + 1
    WHERE sequence_name = @p_sequence_name AND last_value < 9223372036854775807;

    IF @@ROWCOUNT = 0 AND NOT EXISTS (SELECT 1 FROM {{schema}}.sequences WHERE sequence_name = @p_sequence_name)
        BEGIN
            SET @last_value = 1;
            INSERT INTO {{schema}}.sequences (sequence_name, last_value)
            VALUES (@p_sequence_name, @last_value);
        END;

    SELECT @last_value AS last_value
    WHERE @last_value IS NOT NULL;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
