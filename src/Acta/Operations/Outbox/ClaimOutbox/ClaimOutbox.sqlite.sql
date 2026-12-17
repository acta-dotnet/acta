/* Recover expired Claimed leases to Pending, then claim the next due batch and stamp one token + lease from the
   database clock. Both statements run in one source transaction, so the claim sees the recovered rows. */
/* The transaction is one BEGIN IMMEDIATE write lock. Instants are the canonical outbox SQLite ISO text, so the
   clock and lease use strftime, not the ledger's epoch-milliseconds encoding. */
UPDATE {{table_ref}}
SET outbox_status_code = 10 /* OutboxStatus.Pending */, claim_token = NULL, claim_until_utc = NULL
WHERE outbox_status_code = 20 /* OutboxStatus.Claimed */ AND claim_until_utc <= STRFTIME('%Y-%m-%d %H:%M:%f', 'now');

-- A laned row waits while an older row of its lane is Pending or Claimed (OutboxOperations.Source.ClaimAsync).
UPDATE {{table_ref}}
SET
    outbox_status_code = 20 /* OutboxStatus.Claimed */,
    claim_token = @p_claim_token,
    claim_until_utc = STRFTIME('%Y-%m-%d %H:%M:%f', 'now', '+' || CAST(@p_lease_ttl_seconds AS TEXT) || ' seconds')
WHERE
    id IN (
        SELECT c.id
        FROM {{table_ref}} c
        WHERE
            c.outbox_status_code = 10 /* OutboxStatus.Pending */
            AND c.next_attempt_at_utc <= STRFTIME('%Y-%m-%d %H:%M:%f', 'now')
            AND (
                c.lane_name IS NULL
                OR NOT EXISTS (
                    SELECT 1
                    FROM {{table_ref}} e
                    WHERE
                        e.namespace_name = c.namespace_name
                        AND e.lane_name = c.lane_name
                        AND e.id < c.id
                        AND e.outbox_status_code IN (10 /* OutboxStatus.Pending */, 20 /* OutboxStatus.Claimed */)
                )
            )
        ORDER BY c.next_attempt_at_utc ASC, c.id ASC
        LIMIT @p_batch_size
    )
/* A run instant reads back canonical, so a T or Z spelling of the UTC text reads as the same instant; text SQLite
   cannot read comes back as written and fails the read rather than reading as no instant. */
RETURNING
    job_ref, namespace_name, job_name, input_format_id, input,
    idempotency_key, correlation_key, concurrency_key, lane_name, job_priority_code,
    COALESCE(strftime('%Y-%m-%d %H:%M:%f', next_run_at_utc), next_run_at_utc) AS next_run_at_utc,
    delay_seconds, tenant_name, meta, failure_count, id;
