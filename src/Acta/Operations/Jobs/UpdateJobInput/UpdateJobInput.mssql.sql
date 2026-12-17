SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE
        @from_status TINYINT, @from_version BIGINT, @namespace_id INT,
        @lineage_root_job_id BIGINT, @definition_id INT, @tenant_id INT, @execution_number BIGINT,
        @old_format_id TINYINT, @old_input VARBINARY(MAX);
    DECLARE @old_members VARCHAR(100);
    DECLARE @details VARBINARY(MAX) = @p_details;
    DECLARE @details_format_id TINYINT = @p_details_format_id;

    SELECT
        @from_status = r.job_status_code,
        @from_version = r.version,
        @namespace_id = j.namespace_id,
        @lineage_root_job_id = COALESCE(j.lineage_root_job_id, j.job_id),
        @definition_id = j.definition_id,
        @tenant_id = j.tenant_id,
        @execution_number = r.execution_number,
        @old_format_id = j.input_format_id,
        @old_input = j.input
    FROM {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK)
    INNER JOIN {{schema}}.jobs j ON j.job_id = r.job_id
    WHERE r.job_id = @p_job_id
    OPTION (FORCE ORDER, LOOP JOIN);

    IF @from_status IS NULL
        BEGIN

            SELECT
                CAST(2 /* ControlAction.NotFound */ AS TINYINT) AS action,
                CAST(NULL AS TINYINT) AS status,
                CAST(NULL AS BIGINT) AS version;
            GOTO Finish;
        END;

    IF @p_expected_version IS NOT NULL AND @from_version <> @p_expected_version
        BEGIN

            SELECT
                CAST(5 /* ControlAction.VersionConflict */ AS TINYINT) AS action,
                @from_status AS status,
                @from_version AS version;
            GOTO Finish;
        END;

    -- A job that is not in flight and has an input takes the new one, compare-and-set when an expected version is
    -- given.
    IF @from_status = 50 /* JobStatus.Executing */ OR @old_format_id = 0 /* JobPayloadFormat.None */
        BEGIN

            SELECT
                CAST(3 /* ControlAction.Rejected */ AS TINYINT) AS action,
                @from_status AS status,
                @from_version AS version;
            GOTO Finish;
        END;

    UPDATE {{schema}}.jobs
    SET
        input = @p_input,
        input_format_id = @p_input_format_id
    WHERE job_id = @p_job_id;

    -- The input lives on jobs, the version on jobs_state: an update moves it as every other control does.
    UPDATE {{schema}}.jobs_state
    SET
        modified_at_utc = @now,
        version = version + 1
    WHERE job_id = @p_job_id;

    /* The details are the operator's, plus bounded JSON metadata about the previous payload (format name and byte
       count), never the payload itself. The writer's details are a compact JSON object, so the metadata joins it as
       more members before its closing brace. */
    /* Pure ASCII, so VARCHAR -> VARBINARY is UTF-8. */
    IF @old_format_id <> 0 /* JobPayloadFormat.None */
        BEGIN
            SET @old_members =
                '"format":"'
                + CASE @old_format_id
                    WHEN 1 /* JobPayloadFormat.Json */ THEN 'json'
                    WHEN 2 /* JobPayloadFormat.Bytes */ THEN 'bytes'
                    ELSE 'custom-' + CONVERT(VARCHAR(3), @old_format_id)
                END
                + '","bytes":' + CONVERT(VARCHAR(20), DATALENGTH(@old_input));
            SET @details_format_id = 1 /* JobPayloadFormat.Json */;
            SET @details =
                CASE
                    WHEN @p_details IS NULL THEN CONVERT(VARBINARY(MAX), '{' + @old_members + '}')
                    ELSE
                        SUBSTRING(@p_details, 1, DATALENGTH(@p_details) - 1)
                        + CONVERT(VARBINARY(MAX), ',' + @old_members + '}')
                END;
        END;

    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        event_message, actor, details_format_id, details
    )
    VALUES (
        14 /* EventCode.JobInputUpdated */, @now, @namespace_id,
        4 /* EntityKind.Job */, @p_job_id,
        @definition_id, @tenant_id, @lineage_root_job_id,
        @execution_number,
        @p_event_message, @p_actor, @details_format_id, @details
    );

    SELECT
        CAST(1 /* ControlAction.Applied */ AS TINYINT) AS action,
        @from_status AS status,
        @from_version + 1 AS version;

Finish:

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
