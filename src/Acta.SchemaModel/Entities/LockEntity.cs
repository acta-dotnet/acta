namespace Acta;

/// <summary>
/// One row of the lock table, keyed by namespace, kind, key, and slot: a handler's <c>RunWithLockAsync</c> lock, a
/// concurrency slot (slots 0 to N-1 of a key), a rate meter, and a waiting job's turn, which are never held. A lock or
/// slot is held while <see cref="ExpiresAtUtc"/> is ahead of now: acquire steals an expired row, release deletes it, and
/// retention reaps abandoned ones, so the table holds only current holds. <see cref="HoldToken"/> is minted per hold and
/// guards extend and release, so a stale holder can never touch its successor's lock. A lock's fencing token is the next
/// number of the table's sequence, and on SQLite and YugabyteDB the next of its row in <see cref="SequenceEntity"/>.
/// </summary>
[DbTable("locks", FillFactor = 80, AggressiveAutovacuum = true, Sequence = "locks_fence_seq")]
[DbPrimaryKey(Name = "pk_locks", Columns = ["namespace_id", "lock_kind_code", "lock_key", "slot"])]
// Each check binds only the kinds it names, so a kind this build does not know still inserts.
[DbCheck(Name = "ck_locks_slot", Sql = "slot >= 0 AND (lock_kind_code NOT IN (10, 30) OR slot = 0)")]
[DbCheck(
    Name = "ck_locks_next_start",
    Sql = "(lock_kind_code <> 30 OR next_start_at_utc IS NOT NULL)"
        + " AND (lock_kind_code NOT IN (10, 20, 40) OR next_start_at_utc IS NULL)"
)]
[DbIndex(Name = "ix_locks_reclaim_expired", Columns = ["expires_at_utc"], Usage = "lock_reclaim")]
internal sealed class LockEntity : IEntity
{
    /// <summary>The namespace whose worker took the row; a lock, a slot, and a meter stop at the namespace. No FK.</summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>What the row is, one of <see cref="LockKind"/>. Part of the key, so keys of different kinds never collide.</summary>
    [DbColumn("lock_kind_code")]
    public LockKind Kind { get; init; }

    /// <summary>
    /// The caller's key, kept exact and compared bytewise: a <c>RunWithLockAsync</c> key, a concurrency key, or a rate
    /// name, which is folded to lowercase before it gets here.
    /// </summary>
    [DbColumn("lock_key", DbKind.UnicodeString, Size = 128, CaseExact = true)]
    public string Key { get; init; } = default!;

    /// <summary>A concurrency slot's number, a turn's job id, and 0 on a lock and a meter.</summary>
    [DbColumn("slot", DbKind.Int64)]
    public long Slot { get; init; }

    /// <summary>
    /// Job that currently holds (or last held) the lock. No FK; written by the acquire routine for
    /// observability ("which job holds this lock"). Release is token-CAS on the PK, not on this column.
    /// </summary>
    [DbColumn("job_id", DbKind.Int64)]
    public long JobId { get; set; }

    /// <summary>
    /// Instant the current hold expires: held while ahead of now, stealable once at or before it. On a meter it is the
    /// booking state, the next free turn plus the lookback, so it expires when an idle meter's bookings equal a missing
    /// one's; on a turn it is a fixed fifteen minutes past the turn. A job that comes back after its turn was swept is
    /// booked again.
    /// </summary>
    [DbColumn("expires_at_utc", DbKind.UtcInstant)]
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// Per-hold CAS token, minted by the caller on every acquire (fresh insert and steal alike).
    /// Extend and release guard on it, so only the current holder can do either. A meter and a turn
    /// carry <c>Guid.Empty</c>, the sentinel for "no holder": nothing extends or releases them.
    /// </summary>
    [DbColumn("hold_token", DbKind.Guid)]
    public Guid HoldToken { get; set; }

    /// <summary>
    /// A meter's start state, set on a meter and on no other kind: a start is allowed once now reaches it less the
    /// lookback, and each start moves it one interval past the later of it and now.
    /// </summary>
    [DbColumn("next_start_at_utc", DbKind.UtcInstant)]
    public DateTime? NextStartAtUtc { get; set; }
}
