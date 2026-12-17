SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @ns INT, @existing_version BIGINT, @rate_name VARCHAR(128), @name VARCHAR(128), @meter VARCHAR(128), @metered BIT;
    DECLARE @lock_result INT, @lock_resource NVARCHAR(255);
    DECLARE @stamp DATETIME2(3);

    -- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock"): the
    -- definition row and then its slot lock below, and registration writes the slot before its schedules check the row.
    SELECT @lock_resource = N'{{schema}}.schedules.' + CAST(jd.namespace_id AS NVARCHAR(12))
    FROM {{schema}}.definitions jd
    WHERE jd.definition_id = @p_definition_id;

    IF @lock_resource IS NOT NULL
        BEGIN
            EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
            IF @lock_result < 0
                THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;
        END;

    SELECT
        @ns = jd.namespace_id,
        @existing_version = jd.version,
        @rate_name = jd.rate_name,
        @name = jd.definition_name,
        -- The definition is on its meter when it has a rate, declared or overridden, before this update or after it.
        @metered = CASE WHEN jd.rate_limit IS NOT NULL OR jd.rate_limit_override IS NOT NULL OR @p_rate_limit_override IS NOT NULL THEN 1 ELSE 0 END
    FROM {{schema}}.definitions jd WITH (UPDLOCK, ROWLOCK)
    WHERE jd.definition_id = @p_definition_id;

    IF @ns IS NULL
        BEGIN
            SELECT CAST(2 /* DefinitionOverrideAction.NotFound */ AS TINYINT) AS action, CAST(NULL AS BIGINT) AS version;
            GOTO Finish;
        END;

    IF @existing_version <> @p_version
        BEGIN
            SELECT CAST(3 /* DefinitionOverrideAction.VersionConflict */ AS TINYINT) AS action, @existing_version AS version;
            GOTO Finish;
        END;

    SET @meter = LOWER(COALESCE(@rate_name, @name));

    -- The definitions stamp, taken under the schedule lock and past the namespace's newest (docs/sql-internals.md,
    -- "Schedule lock").
    SELECT @stamp = CASE WHEN MAX(d.modified_at_utc) >= DATEADD(millisecond, -1, SYSUTCDATETIME()) THEN DATEADD(millisecond, 1, MAX(d.modified_at_utc)) ELSE SYSUTCDATETIME() END
    FROM {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id)))
    WHERE d.namespace_id = @ns;

    UPDATE {{schema}}.definitions SET
        job_priority_code_override = @p_job_priority_code_override,
        max_attempts_override = @p_max_attempts_override,
        concurrency_limit_override = @p_concurrency_limit_override,
        rate_limit_override = @p_rate_limit_override,
        backoff_override = @p_backoff_override,
        execution_timeout_seconds_override = @p_execution_timeout_seconds_override,
        deadline_seconds_override = @p_deadline_seconds_override,
        deadline_behavior_code_override = @p_deadline_behavior_code_override,
        retention_seconds_override = @p_retention_seconds_override,
        event_recording_code_override = @p_event_recording_code_override,
        alert_profile_code_override = @p_alert_profile_code_override,
        alert_channel_name_override = @p_alert_channel_name_override,
        runbook_url_override = @p_runbook_url_override,
        display_name_override = @p_display_name_override,
        description_override = @p_description_override,
        modified_at_utc = @stamp,
        version = jd.version + 1
    FROM {{schema}}.definitions jd
    WHERE jd.definition_id = @p_definition_id AND jd.version = @p_version;

    -- A definition on a meter carries every sibling that already has a rate (declared or overridden) on the same
    -- effective key with it, so the meter never carries two rates and the last write wins for every participant. One
    -- with no rate only shares the key's name, and its update leaves the meter's override alone.
    UPDATE d
    SET
        rate_limit_override = @p_rate_limit_override,
        modified_at_utc = @stamp,
        version = d.version + 1
    FROM {{schema}}.definitions d WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id))) -- a scan would U-lock other namespaces' rows
    WHERE
        @metered = 1
        AND d.namespace_id = @ns
        AND d.definition_id <> @p_definition_id
        AND (d.rate_limit IS NOT NULL OR d.rate_limit_override IS NOT NULL)
        AND LOWER(COALESCE(d.rate_name, d.definition_name)) = @meter;

    -- The slot's state row and then its jobs row, before any statement below writes either (docs/sql-internals.md,
    -- "Job lock order").
    DECLARE @slot_locks TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
    DECLARE @slots_locked INT;
    INSERT INTO @slot_locks (job_id)
    SELECT j.job_id
    FROM {{schema}}.jobs j WITH (FORCESEEK (ux_jobs_slot (definition_id)))
    WHERE j.definition_id = @p_definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */;

    SELECT @slots_locked = COUNT(*)
    FROM @slot_locks x
    INNER JOIN {{schema}}.jobs_state r WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON r.job_id = x.job_id
    INNER JOIN {{schema}}.jobs sj WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON sj.job_id = r.job_id
    OPTION (FORCE ORDER, LOOP JOIN);

    /* The slot's priority follows between firings: an Idle slot takes the new effective priority here, and one an
       attempt or an operator holds keeps its own until a deploy finds it Idle. */
    /* The state row is sought by key, so the update locks the slot alone and cannot meet a completion that locks a
       child's row and then its slot parent's (docs/sql-internals.md, "Locking reads seek"). */
    UPDATE js
    SET
        job_priority_code = jd.job_priority_code_effective,
        modified_at_utc = @now,
        version = js.version + 1
    FROM {{schema}}.jobs j WITH (FORCESEEK (ux_jobs_slot (definition_id)))
    INNER JOIN {{schema}}.jobs_state js WITH (FORCESEEK) ON js.job_id = j.job_id
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
    WHERE
        j.definition_id = @p_definition_id
        AND j.job_kind_code = 20 /* JobKind.Permanent */
        AND js.job_status_code = 40 /* JobStatus.Idle */
        AND js.job_priority_code <> jd.job_priority_code_effective;

    -- A recurring job's slot is one long-lived job, so it takes the new event recording here, at once, rather than at
    -- the next deploy's registration; an ordinary job keeps the recording it was enqueued with.
    -- It is written after the slot's state row (docs/sql-internals.md, "Job lock order").
    UPDATE j
    SET event_recording_code = jd.event_recording_code_effective
    FROM {{schema}}.jobs j WITH (FORCESEEK (ux_jobs_slot (definition_id)))
    INNER JOIN {{schema}}.definitions jd ON jd.definition_id = j.definition_id
    WHERE
        j.definition_id = @p_definition_id
        AND j.job_kind_code = 20 /* JobKind.Permanent */
        AND j.event_recording_code <> jd.event_recording_code_effective;

    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id,
        event_message, actor, details_format_id, details
    )
    VALUES (
        6 /* EventCode.DefinitionOverridesUpdated */, @now, @ns,
        3 /* EntityKind.Definition */, @p_definition_id,
        @p_definition_id,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    );

    SELECT CAST(1 /* DefinitionOverrideAction.Applied */ AS TINYINT) AS action, @existing_version + 1 AS version;

Finish:

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
