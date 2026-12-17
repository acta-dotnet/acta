/* Token-CAS set-based quarantine of a claimed group in one round trip: exclude each row from normal claims
   (status 90), clear the claim pair, and record its own consumed failure count and bounded error, so a coalesced
   group can partially quarantine. A row whose token no longer matches changes nothing. */
/* Subquery columns are r_-prefixed so unqualified target columns resolve to the outbox table under UPDATE FROM. */
UPDATE {{table_ref}}
SET
    outbox_status_code = 90 /* OutboxStatus.Quarantined */,
    claim_token = NULL,
    claim_until_utc = NULL,
    failure_count = r.r_failure_count,
    failure_message = r.r_failure_message
FROM (
    SELECT
        json_extract(value, '$.job_ref') AS r_job_ref,
        json_extract(value, '$.failure_count') AS r_failure_count,
        json_extract(value, '$.failure_message') AS r_failure_message
    FROM json_each(@p_rows)
) AS r
WHERE
    lower(replace(job_ref, '-', '')) = lower(replace(r.r_job_ref, '-', ''))
    AND claim_token = @p_claim_token COLLATE NOCASE
    AND outbox_status_code = 20 /* OutboxStatus.Claimed */;
