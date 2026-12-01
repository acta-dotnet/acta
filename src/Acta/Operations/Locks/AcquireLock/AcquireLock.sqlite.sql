INSERT INTO {{schema}}.locks (namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token)
VALUES (
    @p_namespace_id,
    10 /* LockKindCode.Lock */,
    @p_lock_key,
    0,
    @p_job_id,
    {{now}} + (@p_lease_ttl_seconds) * 1000,
    @p_hold_token
)
ON CONFLICT (namespace_id, lock_kind_code, lock_key, slot) DO UPDATE
SET
    job_id = excluded.job_id,
    expires_at_utc = excluded.expires_at_utc,
    hold_token = excluded.hold_token
WHERE {{schema}}_locks.expires_at_utc <= {{now}}
RETURNING hold_token;
