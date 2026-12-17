/* Token-CAS set-based delete of a safely-ingested claimed group in one round trip. A stale token matches nothing
   and deletes nothing. */
/* Only Claimed rows can carry a token, so outbox_status_code seeks ix_{table}_claims and the delete reads the
   rows in flight, never the backlog. */
DELETE FROM {{table_ref}}
WHERE
    outbox_status_code = 20 /* OutboxStatus.Claimed */
    AND claim_token = @p_claim_token COLLATE NOCASE
    AND lower(replace(job_ref, '-', '')) IN (SELECT lower(replace(value, '-', '')) FROM json_each(@p_job_refs));
