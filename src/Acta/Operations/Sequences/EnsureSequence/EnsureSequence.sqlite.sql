/* The row is the counter. A sequence that does not exist is stored at the floor and one below it is raised to it; one
   at or above it keeps its number, so a floor never lowers a sequence. The transaction keeps the row's lock to its end,
   so a take of that name waits and adds to what this left. */
INSERT INTO {{schema}}.sequences (sequence_name, last_value)
VALUES (@p_sequence_name, @p_last_value)
ON CONFLICT (sequence_name) DO UPDATE SET last_value = MAX({{schema}}_sequences.last_value, EXCLUDED.last_value)
RETURNING last_value;
