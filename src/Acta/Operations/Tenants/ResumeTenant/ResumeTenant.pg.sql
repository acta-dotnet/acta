/* The schedule lock of every namespace holding a schedule for this tenant, exclusive, in id order, before the
   tenant row and the schedules_state rows (docs/sql-internals.md, "Schedule lock"), so concurrent admissions
   cannot deadlock. */
/* One batch, one transaction; only the final SELECT selects a column. */
SELECT FROM set_config('acta.resume_tenant_ns_ids', ARRAY(
    SELECT DISTINCT s.namespace_id
    FROM {{schema}}.tenants t
    INNER JOIN {{schema}}.schedules s ON s.tenant_id = t.tenant_id
    WHERE t.tenant_name = @p_tenant_name
    ORDER BY s.namespace_id
)::TEXT, true);

SELECT
FROM unnest(current_setting('acta.resume_tenant_ns_ids')::INT4[]) AS x (namespace_id),
    pg_advisory_xact_lock({{schedules_lock_key}}, x.namespace_id) AS resume_tenant_lock;

/* The tenant's row is resumed and audited, and its parked schedules unparked into ix_schedules_state_due, only
   when it is not active yet. */
/* One statement: the row is locked first. */
/* The audit row belongs to the sys namespace the baseline seeds (id 1) and names the tenant. */
WITH target AS (
    SELECT t.tenant_id, t.tenant_status_code, t.version
    FROM {{schema}}.tenants t
    WHERE t.tenant_name = @p_tenant_name
    FOR UPDATE
),
changed AS (
    UPDATE {{schema}}.tenants AS t
    SET tenant_status_code = 10 /* TenantStatus.Active */, modified_at_utc = now(), version = t.version + 1
    FROM target x
    WHERE t.tenant_id = x.tenant_id AND x.tenant_status_code <> 10 /* TenantStatus.Active */
    RETURNING t.tenant_id, t.version
),
audit AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        event_message, actor, details_format_id, details
    )
    SELECT
        44 /* EventCode.TenantResumed */, now(), 1,
        6 /* EntityKind.Tenant */, c.tenant_id,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    FROM changed c
    RETURNING 1
),
unparked AS (
    UPDATE {{schema}}.schedules_state AS st
    SET
        next_evaluation_at_utc = CASE
            WHEN s.schedule_status_code = 30 /* ScheduleStatus.Paused */
                THEN s.paused_until_utc
            WHEN st.evaluation_status_code IN (
                20 /* ScheduleEvaluationStatus.WaitingForCapacity */,
                50 /* ScheduleEvaluationStatus.JobUnavailable */,
                60 /* ScheduleEvaluationStatus.Resumed */
            )
                THEN now()
            ELSE st.next_occurrence_at_utc
        END,
        version = st.version + 1,
        modified_at_utc = now()
    FROM changed c
    INNER JOIN {{schema}}.schedules s ON s.tenant_id = c.tenant_id
    INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
    WHERE
        st.schedule_id = s.schedule_id
        AND s.namespace_id = ANY(current_setting('acta.resume_tenant_ns_ids')::INT4[])
        AND d.definition_status_code <> 240 /* DefinitionStatus.Retired */
        AND st.next_evaluation_at_utc IS NULL
        AND (
            (s.schedule_status_code = 30 /* ScheduleStatus.Paused */ AND s.paused_until_utc IS NOT NULL)
            OR (
                s.schedule_status_code = 10 /* ScheduleStatus.Active */
                AND st.next_occurrence_at_utc IS NOT NULL
                AND st.evaluation_status_code <> 30 /* ScheduleEvaluationStatus.Exhausted */
            )
        )
    RETURNING st.schedule_id
)
SELECT 1 /* ControlAction.Applied */::SMALLINT AS action, c.version AS version
FROM changed c
UNION ALL
SELECT 6 /* ControlAction.AlreadyInState */::SMALLINT AS action, x.version AS version
FROM target x
WHERE x.tenant_status_code = 10 /* TenantStatus.Active */
UNION ALL
SELECT 2 /* ControlAction.NotFound */::SMALLINT AS action, NULL::BIGINT AS version
WHERE NOT EXISTS (SELECT 1 FROM target);
