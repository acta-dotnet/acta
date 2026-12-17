/* A namespace no worker has run in yet is created here, so a calendar can be drafted before the first deploy. */
/* One batch, one transaction; only the final SELECT selects a column. */
INSERT INTO {{schema}}.namespaces (namespace_name, namespace_status_code, created_at_utc, modified_at_utc, version)
SELECT @p_namespace_name, 10 /* NamespaceStatus.Active */, now(), now(), 0
WHERE NOT EXISTS (SELECT 1 FROM {{schema}}.namespaces n WHERE n.namespace_name = @p_namespace_name)
ON CONFLICT (namespace_name) DO NOTHING;

-- The namespace's schedule lock, exclusive, serializes every catalog write in the namespace
-- (docs/sql-internals.md, "Schedule lock"), so the latest version read below is still the family's latest when
-- the draft lands.
SELECT
FROM {{schema}}.namespaces n, pg_advisory_xact_lock({{schedules_lock_key}}, n.namespace_id) AS save_calendar_draft_lock
WHERE n.namespace_name = @p_namespace_name;

-- The name's own lock, across namespaces: two first saves of one name, one shared and one in a namespace, hold different
-- schedule locks, and each would miss the other's uncommitted row in the read below.
SELECT FROM pg_advisory_xact_lock({{calendars_lock_key}}, CAST(@p_calendar_lock_key AS INT4)) AS save_calendar_draft_lock;

-- A name is one family: a namespace's calendar cannot take a shared calendar's name, and a shared one cannot take a
-- name any namespace holds, so a schedule's plain name never resolves two ways.
WITH draft_family AS (
    SELECT
        t.namespace_id,
        COALESCE(l.version, 0) AS latest_version,
        -- A family keeps its first role, so its latest version's role is the family's.
        l.calendar_role_code AS family_role,
        l.content_hash AS latest_content_hash,
        -- A definition the latest version holds, unless that version is Archived, saves nothing and answers that
        -- version.
        COALESCE(
            l.content_hash = @p_content_hash
            AND l.calendar_role_code = @p_calendar_role_code
            AND l.calendar_status_code <> 240 /* CalendarStatus.Archived */,
            false
        ) AS unchanged,
        (
            SELECT MIN(o.namespace_name)
            FROM {{schema}}.calendars x
            INNER JOIN {{schema}}.namespaces o ON o.namespace_id = x.namespace_id
            WHERE
                x.calendar_name = @p_calendar_name
                AND x.namespace_id <> t.namespace_id
                AND (t.namespace_id = 1 /* NameSyntax.SystemNamespaceId */ OR x.namespace_id = 1 /* NameSyntax.SystemNamespaceId */)
        ) AS clash_namespace
    FROM {{schema}}.namespaces t
    LEFT JOIN LATERAL (
        SELECT c.version, c.calendar_role_code, c.content_hash, c.calendar_status_code
        FROM {{schema}}.calendars c
        WHERE
            c.namespace_id = t.namespace_id
            AND c.calendar_name = @p_calendar_name
        ORDER BY c.version DESC
        LIMIT 1
    ) l ON true
    WHERE t.namespace_name = @p_namespace_name
),
saved AS (
    INSERT INTO {{schema}}.calendars (
        namespace_id,
        calendar_name,
        version,
        calendar_role_code,
        definition_format_id,
        definition,
        content_hash,
        calendar_status_code,
        created_at_utc,
        modified_at_utc
    )
    SELECT
        f.namespace_id,
        @p_calendar_name,
        @p_expected_latest_version + 1,
        @p_calendar_role_code,
        @p_definition_format_id,
        @p_definition,
        @p_content_hash,
        10 /* CalendarStatus.Draft */,
        now(),
        now()
    FROM draft_family f
    WHERE
        NOT f.unchanged
        AND f.latest_version = @p_expected_latest_version
        AND (f.family_role IS NULL OR f.family_role = @p_calendar_role_code)
        AND f.clash_namespace IS NULL
    RETURNING calendar_id, namespace_id, version, content_hash
),
audit AS (
    INSERT INTO {{schema}}.events (
        event_code, created_at_utc, namespace_id,
        entity_code, entity_id,
        event_message, actor, details_format_id, details
    )
    SELECT
        4 /* EventCode.CalendarDraftSaved */, now(), s.namespace_id,
        2 /* EntityKind.Calendar */, s.calendar_id,
        @p_event_message, @p_actor, @p_details_format_id, @p_details
    FROM saved s
    RETURNING 1
)
SELECT
    CASE
        WHEN s.calendar_id IS NOT NULL THEN 1 /* ControlAction.Applied */
        WHEN f.unchanged THEN 6 /* ControlAction.AlreadyInState */
        WHEN f.latest_version <> @p_expected_latest_version THEN 5 /* ControlAction.VersionConflict */
        ELSE 3 /* ControlAction.Rejected */
    END::SMALLINT AS action,
    COALESCE(s.version, f.latest_version) AS version,
    COALESCE(s.content_hash, CASE WHEN f.unchanged THEN f.latest_content_hash END) AS content_hash,
    f.family_role,
    f.clash_namespace
FROM draft_family f
LEFT JOIN saved s ON true;
