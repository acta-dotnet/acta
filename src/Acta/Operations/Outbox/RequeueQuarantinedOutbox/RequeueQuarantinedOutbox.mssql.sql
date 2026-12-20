/* Operator requeue: back to Pending, due now, failure budget reset, failure_message kept as evidence. The
   status filter is the whole guard (quarantined rows are never claimed, so no token CAS applies); a NULL id
   set requeues every quarantined row. The returned ids give the tick's event its count and sample of refs. */
-- Seeks by key, so a producer's uncommitted rows never hold it up (docs/sql-internals.md, "Locking reads seek").
UPDATE o
SET
    outbox_status_code = 10 /* OutboxStatus.Pending */,
    failure_count = 0,
    next_attempt_at_utc = SYSUTCDATETIME()
OUTPUT INSERTED.job_ref
FROM {{table_ref}} AS o WITH (FORCESEEK)
WHERE
    o.outbox_status_code = 90 /* OutboxStatus.Quarantined */
    AND (
        @p_job_refs IS NULL
        OR o.job_ref IN (SELECT CAST(value AS UNIQUEIDENTIFIER) FROM OPENJSON(@p_job_refs))
    );
