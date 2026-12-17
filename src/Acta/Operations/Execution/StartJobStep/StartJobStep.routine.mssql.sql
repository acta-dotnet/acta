CREATE OR ALTER PROCEDURE {{schema}}.start_job_step
    @p_job_id BIGINT,
    @p_execution_number BIGINT,
    @p_leased_by_worker_id INT,
    @p_step_name VARCHAR(128),
    @p_at_most_once BIT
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
        DECLARE @version BIGINT;
        DECLARE @rfid TINYINT = 0;
        DECLARE @result VARBINARY(MAX) = NULL;
        DECLARE @rmsg NVARCHAR(512) = NULL;
        DECLARE @state TINYINT;
        DECLARE @started BIGINT;

        /* The step changes only while this attempt holds the job's row (docs/sql-internals.md, "Execution fence"). */
        /* SQL Server update-locks that row to the commit, which also serializes the starts of one step ("Step,
           checkpoint and rate locks"). */
        IF NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
            WHERE
                r.job_id = @p_job_id
                AND r.job_status_code = 50 /* JobStatus.Executing */
                AND r.execution_number = @p_execution_number
                AND r.leased_by_worker_id = @p_leased_by_worker_id
        )
            THROW 50012, 'ACTA:EXECUTION_FENCED:start_job_step: the job is no longer executing this attempt.', 1;

        SELECT
            @state = step_status_code,
            @version = version,
            @rfid = result_format_id,
            @result = result,
            @rmsg = failure_message,
            @started = started_execution_number
        FROM {{schema}}.steps WITH (UPDLOCK)
        WHERE job_id = @p_job_id AND step_name = @p_step_name;

        IF @state IS NULL
            BEGIN
                INSERT INTO {{schema}}.steps (
                    job_id, step_name, step_status_code,
                    result_format_id, started_execution_number, recorded_execution_number,
                    created_at_utc, modified_at_utc, version
                )
                VALUES (
                    @p_job_id, @p_step_name, 10 /* StepStatus.Pending */,
                    0 /* JobPayloadFormat.None */, @p_execution_number, NULL,
                    @now, @now, 0
                );

                SET @outcome = 1 /* StartJobStepOutcomeCode.Invoke */;
                SET @version = 0;
                SET @started = @p_execution_number;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END
        ELSE IF @state = 100 /* StepStatus.Succeeded */
            BEGIN
                SET @outcome = 3 /* StartJobStepOutcomeCode.ReplaySuccess */;
                SET @rmsg = NULL;
            END
        ELSE IF @state = 200 /* StepStatus.Failed */
            BEGIN
                SET @outcome = 4 /* StartJobStepOutcomeCode.Failed */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
            END
        ELSE IF @state = 230 /* StepStatus.Interrupted */
            BEGIN
                -- Terminal at-most-once ambiguity from an earlier replay; re-throw consistently, no mutation.
                SET @outcome = 5 /* StartJobStepOutcomeCode.Interrupted */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END
        ELSE IF @p_at_most_once = 1
            BEGIN
                -- Pending step re-entered on replay under AtMostOnce: the worker died after start_job_step recorded the pending
                -- row but before record_job_step. Do not re-invoke; terminalize the row Interrupted (one transition, one version
                -- bump) and let the orchestration throw StepInterruptedException.
                UPDATE {{schema}}.steps
                SET
                    step_status_code = 230 /* StepStatus.Interrupted */,
                    failure_message = N'At-most-once step re-entered before completion; outcome unknown.',
                    recorded_execution_number = @p_execution_number,
                    modified_at_utc = @now,
                    version = version + 1
                WHERE job_id = @p_job_id AND step_name = @p_step_name;

                SET @version = @version + 1;
                SET @outcome = 5 /* StartJobStepOutcomeCode.Interrupted */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END
        ELSE
            BEGIN
                -- An ordinary step with no success recorded runs again, its row unchanged.
                SET @outcome = 2 /* StartJobStepOutcomeCode.InvokeAgain */;
                SET @rfid = 0 /* JobPayloadFormat.None */;
                SET @result = NULL;
                SET @rmsg = NULL;
            END

        SELECT
            @outcome AS outcome_code,
            @version AS version,
            @rfid AS result_format_id,
            @result AS result,
            @rmsg AS failure_message,
            @started AS started_execution_number;

        IF @entry_trancount = 0
            COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @entry_trancount = 0 AND XACT_STATE() <> 0
            ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
