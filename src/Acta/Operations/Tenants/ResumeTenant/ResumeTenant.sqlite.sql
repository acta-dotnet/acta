DROP TABLE IF EXISTS temp._resume_tenant;

CREATE TEMP TABLE _resume_tenant AS
SELECT t.tenant_id, t.tenant_status_code AS from_status, t.version AS from_version
FROM {{schema}}.tenants t
WHERE t.tenant_name = @p_tenant_name;

INSERT INTO {{schema}}.events (
    event_code,
    created_at_utc,
    namespace_id,
    entity_code,
    entity_id,
    event_message,
    actor,
    details_format_id,
    details)
-- namespace_id 1 is the sys namespace the baseline seeds.
SELECT
    44 /* EventCode.TenantResumed */,
    {{now}},
    1,
    6 /* EntityCode.Tenant */,
    s.tenant_id,
    @p_event_message,
    @p_actor,
    @p_details_format_id,
    @p_details
FROM temp._resume_tenant s
WHERE s.from_status <> 10 /* TenantStatusCode.Active */;

UPDATE {{schema}}.tenants
SET tenant_status_code = 10 /* TenantStatusCode.Active */, modified_at_utc = {{now}}, version = version + 1
WHERE
    tenant_name = @p_tenant_name
    AND tenant_status_code <> 10 /* TenantStatusCode.Active */;

UPDATE {{schema}}.schedules_state AS st
SET
    next_evaluation_at_utc = CASE
        WHEN js.schedule_status_code = 30 /* ScheduleStatusCode.Paused */
            THEN js.paused_until_utc
        WHEN st.evaluation_status_code IN (
            20 /* ScheduleEvaluationStatusCode.WaitingForCapacity */,
            50 /* ScheduleEvaluationStatusCode.JobUnavailable */,
            60 /* ScheduleEvaluationStatusCode.Resumed */
        )
            THEN {{now}}
        ELSE st.next_occurrence_at_utc
    END,
    version = st.version + 1,
    modified_at_utc = {{now}}
FROM temp._resume_tenant s
INNER JOIN {{schema}}.schedules js ON js.tenant_id = s.tenant_id
INNER JOIN {{schema}}.definitions d ON d.definition_id = js.definition_id
WHERE
    s.from_status <> 10 /* TenantStatusCode.Active */
    AND st.schedule_id = js.schedule_id
    AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
    AND st.next_evaluation_at_utc IS NULL
    AND (
        (js.schedule_status_code = 30 /* ScheduleStatusCode.Paused */ AND js.paused_until_utc IS NOT NULL)
        OR (
            js.schedule_status_code = 10 /* ScheduleStatusCode.Active */
            AND st.next_occurrence_at_utc IS NOT NULL
            AND st.evaluation_status_code <> 30 /* ScheduleEvaluationStatusCode.Exhausted */
        )
    );

SELECT
    CASE
        WHEN s.tenant_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN s.from_status = 10 /* TenantStatusCode.Active */ THEN 6 /* ControlAction.AlreadyInState */
        ELSE 1 /* ControlAction.Applied */
    END AS action,
    CASE
        WHEN s.tenant_id IS NULL THEN NULL
        WHEN s.from_status = 10 /* TenantStatusCode.Active */ THEN s.from_version
        ELSE s.from_version + 1
    END AS version
FROM (SELECT 1) one
LEFT JOIN temp._resume_tenant s ON 1 = 1;
