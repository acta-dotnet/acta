namespace Acta;

/// <summary>
/// One durable row per <c>(JobId, Kind, CheckpointName)</c>: variables, signals, sleep timers, the progress checkpoint,
/// child latches, the scheduler's firing envelope, and the job's reset count share this shape, told apart by
/// <see cref="Kind"/> (steps keep their own <c>steps</c> table). Variables, progress and the reset count have a null
/// <see cref="Status"/>; signals and latches move Pending to Set, or to Expired past <see cref="DueAtUtc"/>; timers
/// move Pending to Consumed; the firing envelope moves Pending to its outcome. The composite key is the identity.
/// No foreign key ties a row to its job, since its check would run on every wait and every variable write;
/// retention deletes a job's checkpoints before the job.
/// </summary>
[DbTable("checkpoints", DisableLockEscalation = true, FillFactor = 80, AggressiveAutovacuum = true)]
[DbPrimaryKey(Name = "pk_checkpoints", Columns = ["job_id", "checkpoint_kind_code", "checkpoint_name"])]
[DbCheck(
    Name = "ck_checkpoints_value_pair",
    Sql = "(value_format_id = 0 AND value IS NULL) OR (value_format_id <> 0 AND value IS NOT NULL)"
)]
// Each conjunct binds only the kinds it names, so a kind or status this build does not know still inserts.
[DbCheck(
    Name = "ck_checkpoints_kind_shape",
    Sql = "(checkpoint_kind_code NOT IN (10, 40, 70) OR (checkpoint_status_code IS NULL AND due_at_utc IS NULL))"
        + " AND (checkpoint_kind_code NOT IN (20, 30, 50, 60) OR checkpoint_status_code IS NOT NULL)"
        + " AND (checkpoint_kind_code <> 30 OR due_at_utc IS NOT NULL)"
)]
// The recovery pass's stale-latch read: it reads only Pending latches, the ones parents wait on plus any a parent left
// when it landed terminal, never every checkpoint the namespace retains. The read restates the filter.
[DbIndex(
    Name = "ix_checkpoints_pending_latches",
    Columns = ["job_id", "checkpoint_name"],
    Filter = "checkpoint_kind_code = 50 AND checkpoint_status_code = 10",
    Usage = "maintenance"
)]
internal sealed class CheckpointEntity : IEntity
{
    /// <summary>
    /// Owning Job; retention deletes a job's checkpoints with it. Leading column of the composite PK.
    /// </summary>
    [DbColumn("job_id", DbKind.Int64)]
    public long JobId { get; init; }

    /// <summary>
    /// Which feature owns this checkpoint, one of <see cref="CheckpointKind"/>. Part of the composite PK, so identical
    /// names under different kinds never collide.
    /// </summary>
    [DbColumn("checkpoint_kind_code")]
    public CheckpointKind Kind { get; init; }

    /// <summary>
    /// Checkpoint name. Dotted-kebab ASCII for user variables and signals; <c>sys.progress</c> for the
    /// progress checkpoint; <c>sys.child.{childRef}</c> for child latches; <c>sys.wait-group.{hash}</c>
    /// for a bounded group wait's shared deadline; <c>sys.firing</c> for the scheduler's envelope. The <c>sys.</c>
    /// prefix stays system-reserved for user-writable kinds. Part of the composite PK.
    /// </summary>
    [DbColumn("checkpoint_name", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string CheckpointName { get; init; } = default!;

    /// <summary>
    /// <c>Pending</c> / <c>Set</c> / <c>Expired</c> (signals, child latches), <c>Pending</c> /
    /// <c>Consumed</c> (timers), or <c>Pending</c> / an outcome (the firing envelope). NULL for the stateless kinds
    /// (variable, progress). Bound to
    /// <see cref="Kind"/> with <see cref="DueAtUtc"/> by <c>ck_checkpoints_kind_shape</c>.
    /// </summary>
    [DbColumn("checkpoint_status_code")]
    public CheckpointStatus? Status { get; set; }

    /// <summary>
    /// The named wait's absolute expiration: a timer's due instant, or a bounded signal / child wait's
    /// deadline (NULL on an unbounded wait and on every stateless kind). Written once when the checkpoint is
    /// armed and never extended, so a replay reuses it. Distinct from the Job's <c>next_run_at_utc</c>,
    /// which is the job-level claimability cache derived from it on suspend.
    /// </summary>
    [DbColumn("due_at_utc", DbKind.UtcInstant)]
    public DateTime? DueAtUtc { get; init; }

    /// <summary>
    /// Format-id selector for <see cref="Value"/>. <c>0</c> means no payload (pending signal, timer,
    /// presence-only raise), and is the server default so payload-free kinds omit the pair;
    /// <c>ck_checkpoints_value_pair</c> enforces <c>(value_format_id = 0) = (value IS NULL)</c>.
    /// </summary>
    [DbColumn("value_format_id", DbKind.Byte, Default = DbDefault.Zero)]
    public byte ValueFormatId { get; set; }

    /// <summary>Encoded payload; opaque bytes governed by <see cref="ValueFormatId"/>.</summary>
    [DbColumn("value", DbKind.BinaryPayload)]
    public byte[]? Value { get; set; }

    /// <summary>
    /// The execution of this job that wrote the row's current state. NULL when the last writer was not one of the job's
    /// executions: a raise, a child's landing, an operator verb, the scheduler, or the outbox. Every write names it.
    /// </summary>
    [DbColumn("execution_number", DbKind.Int64)]
    public long? ExecutionNumber { get; set; }

    /// <summary>First-write instant. Rendered server-side via <see cref="DbDefault.UtcNow"/> on INSERT.</summary>
    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>Last write of any kind (state transition, value overwrite); operations bump on every UPDATE.</summary>
    [DbColumn("modified_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime ModifiedAtUtc { get; set; }

    /// <summary>
    /// Optimistic-concurrency token; operations manually increment via <c>SET version = version + 1</c>
    /// on every UPDATE.
    /// </summary>
    [DbColumn("version", DbKind.Int64, Default = DbDefault.Zero)]
    [DbConcurrencyToken]
    public long Version { get; set; }
}
