SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @entry_trancount INT = @@TRANCOUNT;
BEGIN TRY
    IF @entry_trancount = 0
        BEGIN TRANSACTION;

    DECLARE @now DATETIME2(7) = SYSUTCDATETIME();
    DECLARE @lock_result INT;
    DECLARE @lock_resource NVARCHAR(255) = N'{{schema}}.schedules.' + CAST(@p_namespace_id AS NVARCHAR(12));

    -- The namespace's schedule lock, exclusive, before any row lock (docs/sql-internals.md, "Schedule lock").
    EXEC @lock_result = sys.sp_getapplock @lock_resource, 'Exclusive', 'Transaction', -1;
    IF @lock_result < 0
        THROW 51205, 'ACTA:SCHEDULE_LOCK:The namespace schedule lock was not granted (deadlock victim or cancelled).', 1;

    -- Every read of a permanent table seeks its own keys, slots through ux_jobs_slot, so a registration never touches
    -- another namespace's rows (docs/sql-internals.md, "Locking reads seek").

    /* The existing slots' state rows, in id order, before any statement below writes their jobs rows
       (docs/sql-internals.md, "Job lock order"): a deploy never holds a slot's jobs row while it waits for a state
       row. */
    /* Their jobs rows are locked next, so it never holds a state row it wrote while it waits for a jobs row that an
       enqueue of a child holds. */
    DECLARE @slot_locks TABLE (job_id BIGINT NOT NULL PRIMARY KEY);
    DECLARE @slots_locked INT;
    INSERT INTO @slot_locks (job_id)
    SELECT j.job_id
    FROM @p_definitions AS d
    INNER JOIN {{schema}}.jobs AS j WITH (INDEX (ux_jobs_slot), FORCESEEK) ON j.definition_id = d.definition_id
    WHERE j.job_kind_code = 20 /* JobKind.Permanent */;

    SELECT @slots_locked = COUNT(*)
    FROM @slot_locks AS x
    INNER JOIN {{schema}}.jobs_state AS r WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON r.job_id = x.job_id
    INNER JOIN {{schema}}.jobs AS sj WITH (UPDLOCK, ROWLOCK, FORCESEEK) ON sj.job_id = r.job_id
    OPTION (FORCE ORDER, LOOP JOIN);

    -- The permanent jobs whose input this deploy changes, read before the write below overwrites it. An input write
    -- moves the job's version, as an input update does, so one checked against the version it read never lands
    -- unseen.
    DECLARE @input_changed TABLE (job_id BIGINT PRIMARY KEY);
    INSERT INTO @input_changed (job_id)
    SELECT j.job_id
    FROM {{schema}}.jobs AS j WITH (INDEX (ux_jobs_slot), FORCESEEK)
    INNER JOIN @p_definitions AS d ON d.definition_id = j.definition_id
    WHERE
        j.job_kind_code = 20 /* JobKind.Permanent */
        AND (
            j.input_format_id <> d.input_format_id
            OR (j.input IS NULL AND d.input IS NOT NULL)
            OR (j.input IS NOT NULL AND d.input IS NULL)
            OR DATALENGTH(j.input) <> DATALENGTH(d.input)
            OR j.input <> d.input
        );

    /* The slot's event recording is the definition row's effective recording, so an override committed after this
       worker read its catalog stands. */
    /* It is read under the schedule lock. */
    UPDATE j
    SET
        input_format_id = d.input_format_id,
        input = d.input,
        event_recording_code = jd.event_recording_code_effective
    FROM {{schema}}.jobs AS j WITH (INDEX (ux_jobs_slot), FORCESEEK)
    INNER JOIN @p_definitions AS d ON d.definition_id = j.definition_id
    INNER JOIN {{schema}}.definitions AS jd WITH (FORCESEEK) ON jd.definition_id = d.definition_id
    WHERE j.job_kind_code = 20 /* JobKind.Permanent */;

    INSERT INTO {{schema}}.jobs (
        job_kind_code, job_ref, lineage_root_job_id, parent_job_id, correlation_key,
        namespace_id, definition_id,
        input_format_id, input,
        concurrency_key, event_recording_code,
        created_at_utc
    )
    SELECT
        20 /* JobKind.Permanent */,
        d.job_ref,
        NULL,
        NULL,
        NULL,
        @p_namespace_id,
        d.definition_id,
        d.input_format_id,
        d.input,
        NULL,
        jd.event_recording_code_effective,
        @now
    FROM @p_definitions AS d
    INNER JOIN {{schema}}.definitions AS jd WITH (FORCESEEK) ON jd.definition_id = d.definition_id
    WHERE
        -- A PerOccurrence definition has no slot: each admitted occurrence is a root of its own.
        d.scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */
        AND NOT EXISTS (
            SELECT 1
            FROM {{schema}}.jobs AS j WITH (INDEX (ux_jobs_slot), FORCESEEK)
            WHERE j.definition_id = d.definition_id AND j.job_kind_code = 20 /* JobKind.Permanent */
        );

    -- The declaration's priority reaches a slot between firings; one an attempt or an operator holds keeps its own.
    UPDATE r
    SET
        job_priority_code = jd.job_priority_code_effective,
        modified_at_utc = @now,
        version = r.version + 1
    FROM {{schema}}.jobs_state AS r WITH (FORCESEEK)
    INNER JOIN {{schema}}.jobs AS j WITH (INDEX (ux_jobs_slot), FORCESEEK) ON j.job_id = r.job_id
    INNER JOIN @p_definitions AS d ON d.definition_id = j.definition_id
    INNER JOIN {{schema}}.definitions AS jd WITH (FORCESEEK) ON jd.definition_id = d.definition_id
    WHERE
        j.job_kind_code = 20 /* JobKind.Permanent */
        AND r.job_status_code = 40 /* JobStatus.Idle */
        AND r.job_priority_code <> jd.job_priority_code_effective;

    INSERT INTO {{schema}}.jobs_state (
        job_id, namespace_id, job_status_code, job_priority_code, next_run_at_utc,
        execution_number, failure_count, retention_until_utc,
        modified_at_utc, version
    )
    SELECT
        j.job_id,
        @p_namespace_id,
        40 /* JobStatus.Idle */,
        jd.job_priority_code_effective,
        NULL,
        0,
        0,
        NULL,
        @now,
        0
    FROM @p_definitions AS d
    INNER JOIN {{schema}}.jobs AS j WITH (INDEX (ux_jobs_slot), FORCESEEK)
        ON
            j.definition_id = d.definition_id
            AND j.job_kind_code = 20 /* JobKind.Permanent */
    INNER JOIN {{schema}}.definitions AS jd WITH (FORCESEEK) ON jd.definition_id = d.definition_id
    WHERE NOT EXISTS (
        SELECT 1 FROM {{schema}}.jobs_state AS r WITH (FORCESEEK)
        WHERE r.job_id = j.job_id
    )
    OPTION (LOOP JOIN);

    UPDATE r
    SET
        modified_at_utc = @now,
        version = r.version + 1
    FROM {{schema}}.jobs_state AS r WITH (FORCESEEK)
    INNER JOIN @input_changed AS c ON c.job_id = r.job_id;

    DECLARE @slots TABLE (definition_id INT NOT NULL PRIMARY KEY, slot_id BIGINT NOT NULL);

    -- The definition's slot, inserted by this call or found by its kind.
    INSERT INTO @slots (definition_id, slot_id)
    SELECT
        d.definition_id,
        j.job_id
    FROM @p_definitions AS d
    INNER JOIN {{schema}}.jobs AS j WITH (INDEX (ux_jobs_slot), FORCESEEK)
        ON
            j.definition_id = d.definition_id
            AND j.job_kind_code = 20 /* JobKind.Permanent */
    WHERE d.scheduled_delivery_code = 10 /* ScheduledDelivery.Permanent */;

    /* A schedule whose timing changed, or that a deploy brings back from orphaning, is retimed: undecided
       occurrences of the old stream are discarded and the plan's cursor is the first of the new. */
    /* Written at every recording level, and before the declaration, which overwrites the fingerprint and status the
       retime is decided by. */
    /* A schedule name is dotted kebab ASCII. The schedule writes seek by key (docs/sql-internals.md, "Locking reads
       seek"). */
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        details_format_id, details
    )
    SELECT
        40 /* EventCode.ScheduleRetimed */, @now, @p_namespace_id,
        4 /* EntityKind.Job */, s.job_id,
        s.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
        r.execution_number,
        1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' + s.schedule_name + '"}' AS VARBINARY(MAX))
    FROM @p_schedules AS src
    INNER JOIN {{schema}}.schedules AS s WITH (FORCESEEK) ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
    INNER JOIN {{schema}}.jobs AS j WITH (FORCESEEK) ON j.job_id = s.job_id
    INNER JOIN {{schema}}.jobs_state AS r WITH (FORCESEEK) ON r.job_id = s.job_id
    WHERE
        (
            s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
            AND (s.timing_fingerprint <> src.timing_fingerprint OR s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */)
        )
        OR (s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */ AND s.timing_fingerprint = 'retired');

    -- A schedule with no slot records its retime against its definition.
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id,
        details_format_id, details
    )
    SELECT
        40 /* EventCode.ScheduleRetimed */, @now, @p_namespace_id,
        3 /* EntityKind.Definition */, s.definition_id,
        s.definition_id, s.tenant_id,
        1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' + s.schedule_name + '"}' AS VARBINARY(MAX))
    FROM @p_schedules AS src
    INNER JOIN {{schema}}.schedules AS s WITH (FORCESEEK) ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
    WHERE
        s.job_id IS NULL
        AND (
            (
                s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
                AND (s.timing_fingerprint <> src.timing_fingerprint OR s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */)
            )
            OR (s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */ AND s.timing_fingerprint = 'retired')
        );

    -- The cursor is written on a retime, from the plan, on a comeback from orphaning, and when reviving retired dynamic
    -- schedules. A suspended tenant's dynamic schedule stays parked out of ix_schedules_state_due until resumed.
    UPDATE st
    SET
        next_occurrence_at_utc = src.next_occurrence_at_utc,
        next_evaluation_at_utc = CASE
            WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */ THEN s.paused_until_utc
            WHEN tn.tenant_status_code IS NOT NULL AND tn.tenant_status_code <> 10 /* TenantStatus.Active */ THEN NULL
            ELSE src.next_occurrence_at_utc
        END,
        evaluation_status_code = CASE WHEN src.next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
        version = st.version + 1,
        modified_at_utc = @now
    FROM {{schema}}.schedules_state AS st WITH (FORCESEEK)
    INNER JOIN {{schema}}.schedules AS s WITH (FORCESEEK) ON s.schedule_id = st.schedule_id
    INNER JOIN @p_schedules AS src
        ON
            src.definition_id = s.definition_id
            AND src.schedule_name = s.schedule_name
    LEFT JOIN {{schema}}.tenants AS tn WITH (FORCESEEK) ON tn.tenant_id = s.tenant_id
    WHERE
        (
            s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
            AND (
                s.timing_fingerprint <> src.timing_fingerprint
                OR s.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
            )
        )
        OR (s.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */ AND s.timing_fingerprint = 'retired');

    -- A parked schedule waits for a settlement, or for the wake its pausing expiry set. A declaration that changes its
    -- capacity or its expiry wakes it instead, so the admitter decides it under the new one; its cursor and an operator's
    -- pause are left alone. Written before the declaration overwrites what this compares.
    UPDATE st
    SET
        next_evaluation_at_utc = @now,
        evaluation_status_code = 10 /* ScheduleEvaluationStatus.Scheduled */,
        version = st.version + 1,
        modified_at_utc = @now
    FROM {{schema}}.schedules_state AS st WITH (FORCESEEK)
    INNER JOIN {{schema}}.schedules AS s WITH (FORCESEEK) ON s.schedule_id = st.schedule_id
    INNER JOIN @p_schedules AS src
        ON
            src.definition_id = s.definition_id
            AND src.schedule_name = s.schedule_name
    WHERE
        s.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
        AND st.evaluation_status_code IN (20 /* ScheduleEvaluationStatus.WaitingForCapacity */, 50 /* ScheduleEvaluationStatus.JobUnavailable */)
        AND s.schedule_status_code = 10 /* ScheduleStatus.Active */
        AND EXISTS (
            SELECT s.max_outstanding, s.full_behavior_code, s.expire_after_seconds, s.expire_action_code
            EXCEPT
            SELECT src.max_outstanding, src.full_behavior_code, src.expire_after_seconds, src.expire_action_code);

    /* On SQL Server the binary collation sees a case edit of the description, and DATALENGTH one in its trailing
       spaces. */
    UPDATE tgt
    SET
        expression = src.expression,
        time_zone_id = src.time_zone_id,
        expression_kind_code = src.expression_kind_code,
        misfire_strategy_code = src.misfire_strategy_code,
        interval_anchor_at_utc = src.interval_anchor_at_utc,
        timing_fingerprint = src.timing_fingerprint,
        max_outstanding = src.max_outstanding,
        full_behavior_code = src.full_behavior_code,
        expire_after_seconds = src.expire_after_seconds,
        expire_action_code = src.expire_action_code,
        availability_calendar_name = src.availability_calendar_name,
        start_at_utc = src.start_at_utc,
        end_before_utc = src.end_before_utc,
        schedule_status_code = CASE
            WHEN tgt.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
                THEN 10 /* ScheduleStatus.Active */
            ELSE tgt.schedule_status_code
        END,
        description = src.description,
        modified_at_utc = @now,
        version = tgt.version + 1
    FROM {{schema}}.schedules AS tgt WITH (FORCESEEK)
    INNER JOIN @p_schedules AS src
        ON
            src.definition_id = tgt.definition_id
            AND src.schedule_name = tgt.schedule_name
    WHERE
        tgt.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
        AND (
            tgt.schedule_status_code = 240 /* ScheduleStatus.Orphaned */
            OR EXISTS (
                SELECT tgt.expression, tgt.time_zone_id, tgt.expression_kind_code, tgt.misfire_strategy_code,
                    tgt.description COLLATE Latin1_General_100_BIN2, DATALENGTH(tgt.description),
                    tgt.timing_fingerprint, tgt.max_outstanding, tgt.full_behavior_code,
                    tgt.expire_after_seconds, tgt.expire_action_code, tgt.availability_calendar_name,
                    tgt.start_at_utc, tgt.end_before_utc
                EXCEPT
                SELECT src.expression, src.time_zone_id, src.expression_kind_code, src.misfire_strategy_code,
                    src.description, DATALENGTH(src.description),
                    src.timing_fingerprint, src.max_outstanding, src.full_behavior_code,
                    src.expire_after_seconds, src.expire_action_code, src.availability_calendar_name,
                    src.start_at_utc, src.end_before_utc)
        );

    -- Revive dynamic schedules whose definition was previously retired: restore only their fingerprint without touching
    -- their runtime expression, tenant, input, or pause state.
    UPDATE tgt
    SET
        timing_fingerprint = src.timing_fingerprint,
        modified_at_utc = @now,
        version = tgt.version + 1
    FROM {{schema}}.schedules AS tgt WITH (FORCESEEK)
    INNER JOIN @p_schedules AS src
        ON
            src.definition_id = tgt.definition_id
            AND src.schedule_name = tgt.schedule_name
    WHERE
        tgt.schedule_origin_code = 20 /* ScheduleOrigin.Dynamic */
        AND tgt.timing_fingerprint = 'retired';

    INSERT INTO {{schema}}.schedules (
        namespace_id, job_id, definition_id, schedule_name, schedule_origin_code,
        expression, time_zone_id, expression_kind_code, misfire_strategy_code,
        interval_anchor_at_utc, timing_fingerprint,
        max_outstanding, full_behavior_code, expire_after_seconds, expire_action_code,
        availability_calendar_name, start_at_utc, end_before_utc,
        schedule_status_code, paused_until_utc, description,
        created_at_utc, modified_at_utc, version
    )
    SELECT
        @p_namespace_id,
        sl.slot_id,
        src.definition_id,
        src.schedule_name,
        10 /* ScheduleOrigin.Declared */,
        src.expression,
        src.time_zone_id,
        src.expression_kind_code,
        src.misfire_strategy_code,
        src.interval_anchor_at_utc,
        src.timing_fingerprint,
        src.max_outstanding,
        src.full_behavior_code,
        src.expire_after_seconds,
        src.expire_action_code,
        src.availability_calendar_name,
        src.start_at_utc,
        src.end_before_utc,
        10 /* ScheduleStatus.Active */,
        NULL,
        src.description,
        @now,
        @now,
        0
    FROM @p_schedules AS src
    -- A PerOccurrence definition's schedules have no slot, so their job_id is NULL.
    LEFT JOIN @slots AS sl ON sl.definition_id = src.definition_id
    WHERE NOT EXISTS (
        SELECT 1
        FROM {{schema}}.schedules AS tgt WITH (FORCESEEK)
        WHERE
            tgt.definition_id = src.definition_id
            AND tgt.schedule_name = src.schedule_name
    )
    OPTION (LOOP JOIN);

    INSERT INTO {{schema}}.schedules_state (
        schedule_id, namespace_id,
        next_occurrence_at_utc, next_evaluation_at_utc, evaluation_status_code, outstanding_count,
        version, modified_at_utc
    )
    SELECT
        s.schedule_id,
        @p_namespace_id,
        src.next_occurrence_at_utc,
        src.next_occurrence_at_utc,
        CASE WHEN src.next_occurrence_at_utc IS NULL THEN 30 /* ScheduleEvaluationStatus.Exhausted */ ELSE 10 /* ScheduleEvaluationStatus.Scheduled */ END,
        0,
        0,
        @now
    FROM @p_schedules AS src
    INNER JOIN {{schema}}.schedules AS s WITH (FORCESEEK) ON s.definition_id = src.definition_id AND s.schedule_name = src.schedule_name
    WHERE NOT EXISTS (
        SELECT 1
        FROM {{schema}}.schedules_state AS st WITH (FORCESEEK)
        WHERE st.schedule_id = s.schedule_id
    )
    OPTION (LOOP JOIN);

    DECLARE @candidates TABLE (schedule_id INT NOT NULL PRIMARY KEY);

    INSERT INTO @candidates (schedule_id)
    SELECT js.schedule_id
    FROM {{schema}}.schedules AS js WITH (FORCESEEK)
    INNER JOIN @p_definitions AS d ON d.definition_id = js.definition_id
    WHERE
        js.schedule_origin_code = 10 /* ScheduleOrigin.Declared */
        AND js.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
        AND NOT EXISTS (
            SELECT 1
            FROM @p_schedules AS src
            WHERE
                src.definition_id = js.definition_id
                AND src.schedule_name = js.schedule_name
        );

    UPDATE js
    SET
        schedule_status_code = 240 /* ScheduleStatus.Orphaned */,
        paused_until_utc = NULL,
        pause_message = NULL,
        modified_at_utc = @now,
        version = js.version + 1
    FROM {{schema}}.schedules AS js WITH (FORCESEEK)
    INNER JOIN @candidates AS c ON c.schedule_id = js.schedule_id;

    UPDATE st
    SET
        next_occurrence_at_utc = NULL,
        next_evaluation_at_utc = NULL,
        evaluation_status_code = 30 /* ScheduleEvaluationStatus.Exhausted */,
        version = st.version + 1,
        modified_at_utc = @now
    FROM {{schema}}.schedules_state AS st WITH (FORCESEEK)
    INNER JOIN @candidates AS c ON c.schedule_id = st.schedule_id;

    -- A deploy that drops a schedule says so at every recording level, on its slot or, with none, on its definition.
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        definition_id, tenant_id, lineage_root_job_id,
        execution_number,
        details_format_id, details
    )
    SELECT
        35 /* EventCode.ScheduleOrphaned */, @now, @p_namespace_id,
        CASE WHEN js.job_id IS NULL THEN 3 /* EntityKind.Definition */ ELSE 4 /* EntityKind.Job */ END,
        COALESCE(js.job_id, js.definition_id),
        js.definition_id, j.tenant_id, COALESCE(j.lineage_root_job_id, j.job_id),
        COALESCE(r.execution_number, 0),
        1 /* JobPayloadFormat.Json */, CAST('{"schedule":"' + js.schedule_name + '"}' AS VARBINARY(MAX))
    FROM @candidates AS c
    INNER JOIN {{schema}}.schedules AS js WITH (FORCESEEK) ON js.schedule_id = c.schedule_id
    LEFT JOIN {{schema}}.jobs AS j WITH (FORCESEEK) ON j.job_id = js.job_id
    LEFT JOIN {{schema}}.jobs_state AS r WITH (FORCESEEK) ON r.job_id = js.job_id;

    SELECT
        definition_id,
        slot_id
    FROM @slots;

    IF @entry_trancount = 0
        COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @entry_trancount = 0 AND XACT_STATE() <> 0
        ROLLBACK TRANSACTION;
    THROW;
END CATCH;
