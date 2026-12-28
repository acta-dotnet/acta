/* The row is the counter. The first take of a name stores it at 1 and every later one adds one, and the transaction
   keeps the row's lock to its end, so the next take of that name waits and reads what was committed. */
-- A counter that stands at the largest number adds no more and answers no row, which the handler refuses.
INSERT INTO {{schema}}.sequences (sequence_name, last_value)
VALUES (@p_sequence_name, 1)
ON CONFLICT (sequence_name) DO UPDATE SET last_value = {{schema}}_sequences.last_value + 1
WHERE {{schema}}_sequences.last_value < 9223372036854775807
RETURNING last_value;
