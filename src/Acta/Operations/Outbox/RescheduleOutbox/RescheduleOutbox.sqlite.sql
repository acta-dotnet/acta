/* Token-CAS set-based reschedule of a recoverable claimed group: each row returns to Pending with its own bumped
   failure count, per-row backoff added to the source clock, and bounded error; the claim pair clears. A row
   whose token no longer matches changes nothing. */
/* Subquery columns are r_-prefixed so unqualified target columns resolve to the outbox table under UPDATE FROM. */
UPDATE {{table_ref}}
SET
    outbox_status_code = 10 /* OutboxStatus.Pending */,
    claim_token = NULL,
    claim_until_utc = NULL,
    failure_count = r.r_failure_count,
    next_attempt_at_utc = strftime('%Y-%m-%d %H:%M:%f', 'now', '+' || CAST(r.r_backoff_seconds AS TEXT) || ' seconds'),
    failure_message = r.r_failure_message
FROM (
    SELECT
        json_extract(value, '$.job_ref') AS r_job_ref,
        json_extract(value, '$.failure_count') AS r_failure_count,
        json_extract(value, '$.backoff_seconds') AS r_backoff_seconds,
        json_extract(value, '$.failure_message') AS r_failure_message
    FROM json_each(@p_rows)
) AS r
WHERE
    lower(replace(job_ref, '-', '')) = lower(replace(r.r_job_ref, '-', ''))
    AND claim_token = @p_claim_token COLLATE NOCASE
    AND outbox_status_code = 20 /* OutboxStatus.Claimed */;
