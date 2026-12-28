/* The prefix is compared as text and not as a pattern, so no character of it is a wildcard. The row locks_fence_seq is
   Acta's own counter and no sequence of the application. */
SELECT TOP (@p_take)
    s.sequence_name,
    s.last_value
FROM {{schema}}.sequences s
WHERE
    s.sequence_name <> 'locks_fence_seq'
    AND (@p_name_prefix IS NULL OR LEFT(s.sequence_name, LEN(@p_name_prefix)) = @p_name_prefix)
    AND (@p_cursor_sequence_name IS NULL OR s.sequence_name > @p_cursor_sequence_name)
ORDER BY s.sequence_name ASC;

SELECT CASE WHEN @p_include_total IS NOT NULL THEN (
    SELECT COUNT(*)
    FROM {{schema}}.sequences s
    WHERE
        s.sequence_name <> 'locks_fence_seq'
        AND (@p_name_prefix IS NULL OR LEFT(s.sequence_name, LEN(@p_name_prefix)) = @p_name_prefix)
) END;
