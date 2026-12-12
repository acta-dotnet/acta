namespace Acta;

/// <summary>
/// Worker registration and liveness row. One row per worker process; every <c>WorkerRuntime.InitializeAsync</c> call
/// INSERTs a fresh row representing that runtime's lifetime, identified by the DB-assigned <see cref="Id"/>. A single
/// host can produce many rows (multiple containers, multi-runtime processes, restarts), and rows are never reused. The
/// retention sweep deletes terminal workers - <c>Stopped</c> and <c>Dead</c> alike - that lease no Executing job and
/// whose last heartbeat and last write are older than <c>JobsOptions.Retention</c>.
/// </summary>
[DbTable("workers", FillFactor = 80, AggressiveAutovacuum = true)]
[DbPrimaryKey(Name = "pk_workers", Columns = ["worker_id"])]
[DbUniqueIndex(Name = "ux_workers_ref", Columns = ["worker_ref"], Usage = "uniqueness")]
[DbIndex(
    Name = "ix_workers_namespace_status_last_seen",
    Columns = ["namespace_id", "worker_status_code", "last_seen_at_utc"],
    Usage = "dashboard"
)]
[DbIndex(Name = "ix_workers_status_last_seen", Columns = ["worker_status_code", "last_seen_at_utc"], Usage = "maintenance")]
[DbIndex(
    Name = "ix_workers_namespace_last_seen",
    Columns = ["namespace_id", "last_seen_at_utc", "worker_id"],
    Descending = ["last_seen_at_utc", "worker_id"],
    Usage = "dashboard_grid"
)]
[DbForeignKey(
    Name = "fk_workers_namespaces",
    Target = typeof(NamespaceEntity),
    TargetColumn = "namespace_id",
    Column = "namespace_id",
    OnDelete = DbForeignKeyAction.NoAction
)]
[DbCheck(Name = "ck_workers_max_concurrent_executors", Sql = "max_concurrent_executors > 0")]
internal sealed class WorkerEntity : IEntity<int>
{
    /// <summary>
    /// Worker process identifier; never reused.
    /// </summary>
    [DbColumn("worker_id", DbKind.Int32)]
    public int Id { get; init; }

    /// <summary>
    /// Public stable reference exposed to dashboards, HTTP APIs, and event projections in place of the
    /// numeric id; rendered externally as "wrk_" plus the Guid's 32 lowercase hex digits.
    /// Allocated in C# (a UUIDv7 via <see cref="Acta.WorkerRef.New"/>) and passed into the registering
    /// routine, never defaulted by the database.
    /// </summary>
    [DbColumn("worker_ref", DbKind.Guid)]
    public Guid WorkerRef { get; init; }

    /// <summary>
    /// Namespace this worker claims within. Enforced by <c>fk_workers_namespaces</c>.
    /// </summary>
    [DbColumn("namespace_id", DbKind.Int32)]
    public int NamespaceId { get; init; }

    /// <summary>
    /// Worker lifecycle status, written by the <c>StartWorker</c> handler at startup. Crash recovery
    /// flips stale rows to <c>Dead</c> when <see cref="LastSeenAtUtc"/> falls past
    /// <c>JobsOptions.Advanced.WorkerDeadAfter</c>, alongside its stuck-job lease reclaim.
    /// </summary>
    [DbColumn("worker_status_code")]
    public WorkerStatusCode Status { get; set; }

    /// <summary>
    /// Opaque deployment version (git SHA, build number) for triage.
    /// </summary>
    [DbColumn("deployment_version", DbKind.AsciiString, Size = 128, CaseExact = true)]
    public string DeploymentVersion { get; init; } = default!;

    /// <summary>
    /// Hostname or pod name; informational.
    /// </summary>
    [DbColumn("host_name", DbKind.UnicodeString, Size = 256)]
    public string HostName { get; init; } = default!;

    /// <summary>
    /// Acta engine assembly informational version, distinct from <see cref="DeploymentVersion"/> (the
    /// host app's version). Stamped once at registration. NULL when the Acta engine informational
    /// version could not be resolved at registration.
    /// </summary>
    [DbColumn("engine_version", DbKind.AsciiString, Size = 128)]
    public string? EngineVersion { get; init; }

    /// <summary>
    /// Runtime framework description, e.g. ".NET 10.0.0" (<c>RuntimeInformation.FrameworkDescription</c>).
    /// NULL when <c>RuntimeInformation.FrameworkDescription</c> was unavailable at registration.
    /// </summary>
    [DbColumn("dotnet_version", DbKind.AsciiString, Size = 64)]
    public string? DotnetVersion { get; init; }

    /// <summary>
    /// OS process id of the worker process (<c>Environment.ProcessId</c>); informational. NULL when the
    /// OS process id was not captured / unavailable.
    /// </summary>
    [DbColumn("process_id", DbKind.Int32)]
    public int? ProcessId { get; init; }

    /// <summary>
    /// This worker's executor cap (<c>JobsOptions.MaxConcurrentExecutors</c>) recorded at
    /// registration.
    /// </summary>
    [DbColumn("max_concurrent_executors", DbKind.Int32)]
    public int MaxConcurrentExecutors { get; init; }

    /// <summary>
    /// Liveness heartbeat. Written on startup by <c>StartWorker</c> and refreshed every
    /// <c>JobsOptions.Advanced.HeartbeatInterval</c> by <c>WorkerHeartbeat</c> while the worker runs.
    /// </summary>
    [DbColumn("last_seen_at_utc", DbKind.UtcInstant)]
    public DateTime LastSeenAtUtc { get; set; }

    /// <summary>
    /// When this worker's lease window ends unless it heartbeats again: every write of <see cref="LastSeenAtUtc"/>
    /// sets it one <c>JobsOptions.Advanced.LeaseTtl</c> later, by the worker's own options. A reader judges the worker by
    /// this instant, so a host with other options reads the same answer.
    /// </summary>
    [DbColumn("expires_at_utc", DbKind.UtcInstant)]
    public DateTime ExpiresAtUtc { get; set; }

    /// <summary>
    /// Process start time.
    /// </summary>
    [DbColumn("created_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the worker row was last updated. Set server-side on every mutation.</summary>
    [DbColumn("modified_at_utc", DbKind.UtcInstant, Default = DbDefault.UtcNow)]
    public DateTime ModifiedAtUtc { get; set; }

    /// <summary>
    /// Optimistic-concurrency token; SPs manually increment on UPDATE.
    /// </summary>
    [DbColumn("version", DbKind.Int64, Default = DbDefault.Zero)]
    [DbConcurrencyToken]
    public long Version { get; set; }
}
