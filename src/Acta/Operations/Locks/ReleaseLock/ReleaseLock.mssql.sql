DELETE FROM {{schema}}.locks
OUTPUT DELETED.hold_token
WHERE
    namespace_id = @p_namespace_id
    AND lock_kind_code = @p_lock_kind_code
    AND lock_key = @p_lock_key
    AND slot = @p_slot
    AND hold_token = @p_hold_token;
