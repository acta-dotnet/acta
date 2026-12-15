/* Compare-and-swap on the version the delivery read handed out: an attempt whose row moved while the
   send was in flight - resolved by an operator, or settled by a competing worker - writes nothing and
   returns no row, and the caller treats the empty result as "the newer state stands". */

-- The row is locked before the write (docs/sql-internals.md, "Alert lock order").
WITH update_alert_delivery_lock AS (
    SELECT a.alert_id
    FROM {{schema}}.alerts a
    WHERE a.alert_id = @p_alert_id
    FOR UPDATE
)
UPDATE {{schema}}.alerts a
SET
    delivery_status_code = @p_delivery_status_code,
    retry_count = @p_retry_count,
    retry_after_utc = @p_retry_after_utc,
    modified_at_utc = now(),
    version = a.version + 1
FROM update_alert_delivery_lock k
WHERE
    a.alert_id = k.alert_id
    AND a.version = @p_version
RETURNING a.alert_id;
