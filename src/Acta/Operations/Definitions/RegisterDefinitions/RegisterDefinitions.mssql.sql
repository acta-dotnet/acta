SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @lock_result INT;
    DECLARE @stamp DATETIME2(3);
    DECLARE @lock_resource NVARCHAR(255) = N'{{schema}}.schedules.' + CAST(@p_namespace_id AS NVARCHAR(12));

    -- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"): the update
    -- and the insert below lock definition rows in different orders, so two registrations of one namespace serialize.
    EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
    IF @lock_result < 0
        THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

    -- The definitions stamp, taken under the schedule lock and past the namespace's newest (docs/sql-internals.md,
    -- "Schedule lock").
    SELECT @stamp = CASE WHEN MAX(d.modified_at_utc) >= DATEADD(millisecond, -1, SYSUTCDATETIME()) THEN DATEADD(millisecond, 1, MAX(d.modified_at_utc)) ELSE SYSUTCDATETIME() END
    FROM {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id)))
    WHERE d.namespace_id = @p_namespace_id;

    UPDATE jd SET
        definition_status_code = 10 /* DefinitionStatus.Active */,
        input_type_name = src.input_type_name,
        result_type_name = src.result_type_name,
        input_format_id = src.input_format_id,
        input_format_name = src.input_format_name,
        result_format_id = src.result_format_id,
        result_format_name = src.result_format_name,
        job_priority_code = src.job_priority_code,
        max_attempts = src.max_attempts,
        concurrency_limit = src.concurrency_limit,
        rate_limit = src.rate_limit,
        rate_name = src.rate_name,
        lane_name = src.lane_name,
        backoff = src.backoff,
        execution_timeout_seconds = src.execution_timeout_seconds,
        deadline_seconds = src.deadline_seconds,
        deadline_behavior_code = src.deadline_behavior_code,
        retention_seconds = src.retention_seconds,
        event_recording_code = src.event_recording_code,
        alert_profile_code = src.alert_profile_code,
        firing_failure_policy_code = src.firing_failure_policy_code,
        scheduled_delivery_code = src.scheduled_delivery_code,
        default_input_format_id = src.default_input_format_id,
        default_input = src.default_input,
        tenant_requirement_code = src.tenant_requirement_code,
        alert_channel_name = src.alert_channel_name,
        runbook_url = src.runbook_url,
        display_name = src.display_name,
        description = src.description,
        definition_hash = src.definition_hash,
        manifest = src.manifest,
        input_template_json = src.input_template_json,
        modified_at_utc = @stamp,
        version = jd.version + 1
    -- Every read of definitions seeks the namespace's names (docs/sql-internals.md, "Locking reads seek").
    FROM {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
    INNER JOIN @p_definitions src
        ON jd.namespace_id = @p_namespace_id AND jd.definition_name = src.definition_name
    -- An unchanged Active row is left as it is: version and modified_at_utc stay, so no operator CAS fails and no
    -- worker reloads.
    WHERE
        jd.definition_status_code <> 10 /* DefinitionStatus.Active */
        OR jd.definition_hash <> src.definition_hash;

    INSERT INTO {{schema}}.definitions (
        namespace_id, definition_name, definition_status_code,
        input_type_name, result_type_name,
        input_format_id, input_format_name,
        result_format_id, result_format_name,
        job_priority_code, max_attempts, concurrency_limit,
        rate_limit, rate_name, lane_name,
        backoff,
        execution_timeout_seconds,
        deadline_seconds,
        deadline_behavior_code,
        retention_seconds,
        event_recording_code, alert_profile_code, firing_failure_policy_code, scheduled_delivery_code,
        default_input_format_id, default_input,
        tenant_requirement_code,
        alert_channel_name, runbook_url,
        display_name, description,
        definition_hash, created_deployment_version,
        created_at_utc, modified_at_utc, version,
        manifest, input_template_json
    )
    SELECT
        @p_namespace_id,
        src.definition_name,
        10 /* DefinitionStatus.Active */,
        src.input_type_name,
        src.result_type_name,
        src.input_format_id,
        src.input_format_name,
        src.result_format_id,
        src.result_format_name,
        src.job_priority_code,
        src.max_attempts,
        src.concurrency_limit,
        src.rate_limit,
        src.rate_name,
        src.lane_name,
        src.backoff,
        src.execution_timeout_seconds,
        src.deadline_seconds,
        src.deadline_behavior_code,
        src.retention_seconds,
        src.event_recording_code,
        src.alert_profile_code,
        src.firing_failure_policy_code,
        src.scheduled_delivery_code,
        src.default_input_format_id,
        src.default_input,
        src.tenant_requirement_code,
        src.alert_channel_name,
        src.runbook_url,
        src.display_name,
        src.description,
        src.definition_hash,
        @p_created_deployment_version,
        @now,
        @stamp,
        0,
        src.manifest,
        src.input_template_json
    FROM @p_definitions src
    WHERE NOT EXISTS (
        SELECT 1 FROM {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
        WHERE jd.namespace_id = @p_namespace_id AND jd.definition_name = src.definition_name
    );

    SELECT
        jd.definition_name AS def_name,
        jd.definition_id AS def_id
    FROM @p_definitions src
    INNER JOIN {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id, definition_name)))
        ON jd.namespace_id = @p_namespace_id AND jd.definition_name = src.definition_name;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
