/* Operator discard: the Quarantined row is deleted outright, and the returned ids give the applying tick's
   event its count and its sample of refs. Only status 90 qualifies (an in-flight claimed row can never be
   deleted); a NULL id set discards every quarantined row. */
-- Seeks by key, so a producer's uncommitted rows never hold it up (docs/sql-internals.md, "Locking reads seek").
DELETE o
OUTPUT DELETED.job_ref
FROM {{table_ref}} AS o WITH (FORCESEEK)
WHERE
    o.outbox_status_code = 90 /* OutboxStatus.Quarantined */
    AND (
        @p_job_refs IS NULL
        OR o.job_ref IN (SELECT CAST(value AS UNIQUEIDENTIFIER) FROM OPENJSON(@p_job_refs))
    );
