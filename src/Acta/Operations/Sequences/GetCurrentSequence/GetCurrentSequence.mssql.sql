-- The read skips no locked row: a skipped one would answer that the sequence does not exist.
SELECT s.last_value
FROM {{schema}}.sequences s
WHERE s.sequence_name = @p_sequence_name;
