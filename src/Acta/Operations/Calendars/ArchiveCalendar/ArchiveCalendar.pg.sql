-- One batch, one transaction; only the final SELECT selects a column. The namespace's schedule lock, exclusive,
-- comes first (docs/sql-internals.md, "Schedule lock"), so no registration binds the family between the count and the
-- archive.
SELECT FROM set_config('acta.archive_calendar_namespace_id', ARRAY(
    SELECT n.namespace_id
    FROM {{schema}}.namespaces n
    WHERE n.namespace_name = @p_namespace_name
)::text, true);

SELECT
FROM unnest(current_setting('acta.archive_calendar_namespace_id')::INT4[]) AS x (namespace_id),
    pg_advisory_xact_lock({{schedules_lock_key}}, x.namespace_id) AS archive_calendar_lock;

-- By the id the lock took: a namespace the lookup did not find is NotFound, even when its first draft and publication
-- have committed since.
WITH target AS (
    SELECT
        c.calendar_id,
        c.namespace_id,
        c.version,
        (
            SELECT COUNT(*)
            FROM {{schema}}.schedules s
            INNER JOIN {{schema}}.definitions d ON d.definition_id = s.definition_id
            WHERE
                (s.namespace_id = c.namespace_id OR c.namespace_id = 1 /* NameSyntax.SystemNamespaceId */)
                AND s.schedule_status_code <> 240 /* ScheduleStatusCode.Orphaned */
                AND d.definition_status_code <> 240 /* DefinitionStatusCode.Retired */
                AND (
                    (
                        s.expression_kind_code = 30 /* ScheduleExpressionKindCode.Calendar */
                        AND s.expression = c.calendar_name
                    )
                    OR s.availability_calendar_name = c.calendar_name
                )
        )::INT4 AS dependent_count
    FROM {{schema}}.calendars c
    WHERE
        c.namespace_id = ANY(current_setting('acta.archive_calendar_namespace_id')::INT4[])
        AND c.calendar_name = @p_calendar_name
        AND c.calendar_status_code = 20 /* CalendarStatusCode.Published */
),
archived AS (
    UPDATE {{schema}}.calendars AS c
    SET calendar_status_code = 240 /* CalendarStatusCode.Archived */, modified_at_utc = now()
    FROM target t
    WHERE
        c.calendar_id = t.calendar_id
        AND t.version = @p_expected_current_version
        AND t.dependent_count = 0
    RETURNING c.calendar_id, c.namespace_id
),
audit AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        event_message, actor, details_format_id, details
    )
    SELECT
        3 /* EventCode.CalendarArchived */, now(), a.namespace_id,
        2 /* EntityCode.Calendar */, a.calendar_id,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    FROM archived a
    RETURNING 1
)
SELECT
    CASE
        WHEN t.calendar_id IS NULL THEN 2 /* ControlAction.NotFound */
        WHEN a.calendar_id IS NOT NULL THEN 1 /* ControlAction.Applied */
        WHEN t.version <> @p_expected_current_version THEN 5 /* ControlAction.VersionConflict */
        ELSE 3 /* ControlAction.Rejected */
    END::SMALLINT AS action,
    t.version,
    COALESCE(t.dependent_count, 0) AS dependent_count
FROM (SELECT 1) one
LEFT JOIN target t ON true
LEFT JOIN archived a ON true;
