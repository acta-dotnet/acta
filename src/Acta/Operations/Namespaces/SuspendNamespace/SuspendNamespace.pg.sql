/* The namespace's schedule lock, exclusive, before the row lock (docs/sql-internals.md, "Schedule lock"), so an
   admission or a manual firing that read the namespace Active lands before the suspension or, after it, admits
   nothing. */
/* One batch, one transaction; only the final SELECT selects a column. The lock is a statement of its own. */
SELECT FROM set_config('acta.suspend_namespace_id', ARRAY(
    SELECT n.namespace_id
    FROM {{schema}}.namespaces n
    WHERE n.namespace_name = @p_namespace_name
)::text, true);

SELECT
FROM unnest(current_setting('acta.suspend_namespace_id')::INT4[]) AS x (namespace_id),
    pg_advisory_xact_lock({{schedules_lock_key}}, x.namespace_id) AS suspend_namespace_lock;

/* The row locked after it is the one the lock names; a name the lookup found no row for is NotFound, even when a
   worker has created it since. */
/* The name's row is suspended and audited only when it is not suspended yet. */
WITH target AS (
    SELECT n.namespace_id, n.namespace_status_code, n.version
    FROM {{schema}}.namespaces n
    WHERE n.namespace_id = ANY(current_setting('acta.suspend_namespace_id')::INT4[])
    FOR UPDATE
),
suspended AS (
    UPDATE {{schema}}.namespaces AS n
    SET namespace_status_code = 20 /* NamespaceStatus.Suspended */, modified_at_utc = now(), version = n.version + 1
    FROM target t
    WHERE n.namespace_id = t.namespace_id AND t.namespace_status_code <> 20 /* NamespaceStatus.Suspended */
    RETURNING n.namespace_id, n.version
),
audit AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        event_message, actor, details_format_id, details
    )
    SELECT
        29 /* EventCode.NamespaceSuspended */, now(), s.namespace_id,
        5 /* EntityKind.Namespace */, s.namespace_id,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    FROM suspended s
    RETURNING 1
)
SELECT 1 /* ControlAction.Applied */::SMALLINT AS action, s.version AS version
FROM suspended s
UNION ALL
SELECT 6 /* ControlAction.AlreadyInState */::SMALLINT AS action, t.version AS version
FROM target t
WHERE t.namespace_status_code = 20 /* NamespaceStatus.Suspended */
UNION ALL
SELECT 2 /* ControlAction.NotFound */::SMALLINT AS action, NULL::BIGINT AS version
WHERE NOT EXISTS (SELECT 1 FROM target);
