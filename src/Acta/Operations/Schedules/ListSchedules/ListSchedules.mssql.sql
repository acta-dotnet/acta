-- Two forms, chosen by @p_live_only: the live list seeks upcoming occurrences in due order, and the full list,
-- every schedule with a NULL cursor included, pages by the schedule's key.
IF @p_live_only IS NOT NULL
    BEGIN
        SELECT TOP (@p_take)
            s.schedule_id,
            s.job_id,
            s.definition_id,
            ns.namespace_name AS job_namespace,
            jd.definition_name AS job_name,
            s.schedule_name,
            s.expression_kind_code AS expression_kind,
            s.expression,
            s.time_zone_id,
            s.misfire_strategy_code AS misfire_strategy,
            st.next_occurrence_at_utc,
            st.next_evaluation_at_utc,
            st.evaluation_status_code AS evaluation_status,
            s.schedule_status_code AS status,
            s.paused_until_utc,
            s.created_at_utc,
            s.modified_at_utc,
            s.version,
            sj.job_ref,
            s.max_outstanding,
            st.outstanding_count,
            s.full_behavior_code AS full_behavior,
            jd.scheduled_delivery_code AS scheduled_delivery,
            s.expire_after_seconds,
            s.expire_action_code AS expire_action,
            s.availability_calendar_name,
            s.start_at_utc,
            s.end_before_utc,
            s.schedule_origin_code AS origin,
            t.tenant_name,
            CAST(CASE WHEN s.input_format_id IS NOT NULL AND s.input_format_id <> 0 /* JobPayloadFormat.None */ THEN 1 ELSE 0 END AS BIT) AS has_input
        FROM {{schema}}.schedules_state st WITH (FORCESEEK (ix_schedules_state_namespace_next (namespace_id)))
        JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = st.schedule_id
        JOIN {{schema}}.namespaces ns ON ns.namespace_id = st.namespace_id
        JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = s.definition_id
        LEFT JOIN {{schema}}.jobs sj WITH (FORCESEEK) ON sj.job_id = s.job_id
        LEFT JOIN {{schema}}.tenants t WITH (FORCESEEK) ON t.tenant_id = s.tenant_id
        WHERE
            st.next_occurrence_at_utc IS NOT NULL
            AND s.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
            AND jd.definition_status_code <> 240 /* DefinitionStatus.Retired */
            AND (@p_namespace_name IS NULL OR ns.namespace_name = @p_namespace_name)
            AND (@p_job_name IS NULL OR jd.definition_name = @p_job_name)
            AND (@p_schedule_origin_code IS NULL OR s.schedule_origin_code = @p_schedule_origin_code)
            AND (@p_tenant_name IS NULL OR t.tenant_name = @p_tenant_name)
            AND (
                @p_cursor_next_occurrence_at_utc IS NULL
                OR st.next_occurrence_at_utc > @p_cursor_next_occurrence_at_utc
                OR (st.next_occurrence_at_utc = @p_cursor_next_occurrence_at_utc AND st.schedule_id > @p_cursor_id)
            )
        ORDER BY st.next_occurrence_at_utc ASC, st.schedule_id ASC
        OPTION (RECOMPILE);

        SELECT
            CASE WHEN @p_include_total IS NOT NULL THEN (
                SELECT COUNT(*)
                FROM {{schema}}.schedules_state st WITH (FORCESEEK (ix_schedules_state_namespace_next (namespace_id)))
                JOIN {{schema}}.schedules s WITH (FORCESEEK) ON s.schedule_id = st.schedule_id
                JOIN {{schema}}.namespaces ns ON ns.namespace_id = st.namespace_id
                JOIN {{schema}}.definitions jd WITH (FORCESEEK) ON jd.definition_id = s.definition_id
                LEFT JOIN {{schema}}.tenants t WITH (FORCESEEK) ON t.tenant_id = s.tenant_id
                WHERE
                    st.next_occurrence_at_utc IS NOT NULL
                    AND s.schedule_status_code <> 240 /* ScheduleStatus.Orphaned */
                    AND jd.definition_status_code <> 240 /* DefinitionStatus.Retired */
                    AND (@p_namespace_name IS NULL OR ns.namespace_name = @p_namespace_name)
                    AND (@p_job_name IS NULL OR jd.definition_name = @p_job_name)
                    AND (@p_schedule_origin_code IS NULL OR s.schedule_origin_code = @p_schedule_origin_code)
                    AND (@p_tenant_name IS NULL OR t.tenant_name = @p_tenant_name)
            ) END
        OPTION (RECOMPILE);
    END
ELSE
    BEGIN
        SELECT TOP (@p_take)
            s.schedule_id,
            s.job_id,
            s.definition_id,
            ns.namespace_name AS job_namespace,
            jd.definition_name AS job_name,
            s.schedule_name,
            s.expression_kind_code AS expression_kind,
            s.expression,
            s.time_zone_id,
            s.misfire_strategy_code AS misfire_strategy,
            st.next_occurrence_at_utc,
            st.next_evaluation_at_utc,
            st.evaluation_status_code AS evaluation_status,
            s.schedule_status_code AS status,
            s.paused_until_utc,
            s.created_at_utc,
            s.modified_at_utc,
            s.version,
            sj.job_ref,
            s.max_outstanding,
            st.outstanding_count,
            s.full_behavior_code AS full_behavior,
            jd.scheduled_delivery_code AS scheduled_delivery,
            s.expire_after_seconds,
            s.expire_action_code AS expire_action,
            s.availability_calendar_name,
            s.start_at_utc,
            s.end_before_utc,
            s.schedule_origin_code AS origin,
            t.tenant_name,
            CAST(CASE WHEN s.input_format_id IS NOT NULL AND s.input_format_id <> 0 /* JobPayloadFormat.None */ THEN 1 ELSE 0 END AS BIT) AS has_input
        FROM {{schema}}.namespaces ns
        JOIN {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id)))
            ON jd.namespace_id = ns.namespace_id
        JOIN {{schema}}.schedules s WITH (FORCESEEK (ux_schedules_definition_name (definition_id)))
            ON s.definition_id = jd.definition_id
        LEFT JOIN {{schema}}.schedules_state st WITH (FORCESEEK) ON st.schedule_id = s.schedule_id
        LEFT JOIN {{schema}}.jobs sj WITH (FORCESEEK) ON sj.job_id = s.job_id
        LEFT JOIN {{schema}}.tenants t WITH (FORCESEEK) ON t.tenant_id = s.tenant_id
        WHERE
            (@p_namespace_name IS NULL OR ns.namespace_name = @p_namespace_name)
            AND (@p_job_name IS NULL OR jd.definition_name = @p_job_name)
            AND (@p_schedule_origin_code IS NULL OR s.schedule_origin_code = @p_schedule_origin_code)
            AND (@p_tenant_name IS NULL OR t.tenant_name = @p_tenant_name)
            AND (@p_cursor_id IS NULL OR s.schedule_id > @p_cursor_id)
        ORDER BY s.schedule_id ASC
        OPTION (RECOMPILE);

        SELECT
            CASE WHEN @p_include_total IS NOT NULL THEN (
                SELECT COUNT(*)
                FROM {{schema}}.namespaces ns
                JOIN {{schema}}.definitions jd WITH (FORCESEEK (ux_definitions_namespace_name (namespace_id)))
                    ON jd.namespace_id = ns.namespace_id
                JOIN {{schema}}.schedules s WITH (FORCESEEK (ux_schedules_definition_name (definition_id)))
                    ON s.definition_id = jd.definition_id
                LEFT JOIN {{schema}}.tenants t WITH (FORCESEEK) ON t.tenant_id = s.tenant_id
                WHERE
                    (@p_namespace_name IS NULL OR ns.namespace_name = @p_namespace_name)
                    AND (@p_job_name IS NULL OR jd.definition_name = @p_job_name)
                    AND (@p_schedule_origin_code IS NULL OR s.schedule_origin_code = @p_schedule_origin_code)
                    AND (@p_tenant_name IS NULL OR t.tenant_name = @p_tenant_name)
            ) END
        OPTION (RECOMPILE);
    END;
