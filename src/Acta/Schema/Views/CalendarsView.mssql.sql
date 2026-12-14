SELECT
    c.calendar_id,
    ns.namespace_name,
    c.calendar_name,
    c.version,
    {{decode:calendar-role:c.calendar_role_code}} AS calendar_role,
    c.calendar_role_code,
    CASE
        WHEN
            c.definition_format_id = 1 /* JobPayloadFormat.Json */
            THEN ISNULL(CAST(NULL AS VARCHAR(MAX)) COLLATE Latin1_General_100_BIN2_UTF8, c.definition)
    END AS definition_text,
    c.content_hash,
    {{decode:calendar-status:c.calendar_status_code}} AS calendar_status,
    c.calendar_status_code,
    c.created_at_utc,
    c.published_at_utc,
    c.modified_at_utc
FROM {{schema}}.calendars AS c
JOIN {{schema}}.namespaces AS ns ON ns.namespace_id = c.namespace_id
