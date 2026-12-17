CREATE OR ALTER PROCEDURE {{schema}}.record_job_step
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_step_name VARCHAR(128),
    @p_succeeded BIT,
    @p_result_format_id TINYINT,
    @p_result VARBINARY(MAX),
    @p_failure_message NVARCHAR(512),
    @p_version BIGINT,
    @p_reset_count BIGINT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @entry_trancount INT = @@TRANCOUNT;
    BEGIN TRY
        IF @entry_trancount = 0
            BEGIN TRANSACTION;

        DECLARE @now DATETIME2(3) = SYSUTCDATETIME();
        DECLARE @outcome SMALLINT;

        /* The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
        /* SQL Server update-locks that row to the commit, before the step row. */
        IF NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
            WHERE
                r.job_id = @p_job_id
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.execution_number = @p_execution_number
                AND r.leased_by_worker_id = @p_leased_by_worker_id
        )
            THROW 50012, 'ACTA:EXECUTION_FENCED:record_job_step: the job is no longer executing this attempt.', 1;

        DECLARE @written INT;

        IF @p_version IS NULL
            BEGIN
                /* An ordinary step has no start row, and this one write stores its success: only while no row holds the name,
                   and while the job's reset count is the one the body began under. */
                /* One fenced write of the job holds the lock above at a time, a reset included, so both reads stand to the
                   commit. */
                INSERT INTO {{schema}}.steps (
                    job_id, step_name, step_status_code,
                    result_format_id, result, started_execution_number, recorded_execution_number,
                    created_at_utc, modified_at_utc, version
                )
                SELECT
                    @p_job_id, @p_step_name, 100 /* StepStatus.Succeeded */,
                    @p_result_format_id, @p_result, NULL, @p_execution_number,
                    @now, @now, 0
                WHERE
                    @p_reset_count = COALESCE((
                        SELECT c.version
                        FROM {{schema}}.checkpoints c
                        WHERE
                            c.job_id = @p_job_id
                            AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */
                            AND c.checkpoint_name = 'sys.reset'
                    ), 0)
                    AND NOT EXISTS (
                        SELECT 1
                        FROM {{schema}}.steps s
                        WHERE s.job_id = @p_job_id AND s.step_name = @p_step_name
                    );

                SET @written = @@ROWCOUNT;
            END
        ELSE
            BEGIN
                -- Only an at-most-once body records a failure, and the failure ends the step Failed. The reset count is checked
                -- here too: a reset removes the row, and a later start of the name makes another at the same version.
                UPDATE {{schema}}.steps
                SET
                    step_status_code = CASE WHEN @p_succeeded = 1 THEN 100 /* StepStatus.Succeeded */ ELSE 200 /* StepStatus.Failed */ END,
                    result_format_id = @p_result_format_id,
                    result = @p_result,
                    failure_message = @p_failure_message,
                    recorded_execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE
                    job_id = @p_job_id
                    AND step_name = @p_step_name
                    AND version = @p_version
                    AND @p_reset_count = COALESCE((
                        SELECT c.version
                        FROM {{schema}}.checkpoints c
                        WHERE
                            c.job_id = @p_job_id
                            AND c.checkpoint_kind_code = 70 /* CheckpointKind.Reset */
                            AND c.checkpoint_name = 'sys.reset'
                    ), 0);

                SET @written = @@ROWCOUNT;
            END

        IF @written = 0
            SET @outcome = 4 /* RecordJobStepOutcomeCode.StaleVersion */;
        ELSE IF @p_succeeded = 1
            SET @outcome = 1 /* RecordJobStepOutcomeCode.Succeeded */;
        ELSE
            SET @outcome = 3 /* RecordJobStepOutcomeCode.Failed */;

        SELECT @outcome AS outcome_code;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
