namespace Acta;

/// <summary><see cref="ExecutionOperations.ClaimJobsAsync"/>: one routine call claims up to the batch; a batch of none claims nothing.</summary>
internal sealed class ClaimJobsHandler(IDbSession session)
{
    public async Task<ClaimJobsResponse> HandleAsync(ClaimJobsCommand command, CancellationToken ct)
    {
        var options = command.Options;
        if (options.MaxBatch <= 0)
        {
            return ClaimJobsResponse.Empty;
        }

        var rows = await session.ExecuteAsync(
            new StoreCommand("ClaimJobs"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.NamespaceId, options.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, options.WorkerId);
                cmd.Add(session.Dialect, ActaSchema.Sql.ClaimLimit, options.MaxBatch);
                cmd.Add(session.Dialect, ActaSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds);
                session.Dialect.BindExcludedDefinitionIds(cmd, options.ExcludedDefinitionIds);
                cmd.Add(session.Dialect, ActaSchema.Sql.ClaimFromUtc, options.ClaimFromUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.ClaimFromPriority, (byte?)options.ClaimFromPriority);
                if (session.Dialect.Provider == DbProvider.Postgres)
                {
                    cmd.Add(session.Dialect, ActaSchema.Sql.ClaimLockKey, AdvisoryLockKey.Claims(session.Schema));
                }
            },
            DbProjectionResolver.Resolve<ClaimJobsRow>(session.LedgerName),
            ct
        );
        return Map(rows);
    }

    /// <summary>Job rows become claimed jobs; the sentinel row, its job id null, becomes the horizon.</summary>
    private static ClaimJobsResponse Map(IReadOnlyList<ClaimJobsRow> rows)
    {
        if (rows.Count == 0)
        {
            return ClaimJobsResponse.Empty;
        }

        ClaimHorizon? horizon = null;
        var jobs = new List<ClaimedJob>(rows.Count);
        foreach (var row in rows)
        {
            if (row.JobId is null)
            {
                horizon = new ClaimHorizon(
                    row.DbNowUtc ?? throw new InvalidOperationException("claim returned a horizon row with NULL db_now."),
                    row.NextReadyAtUtc
                );
            }
            else
            {
                jobs.Add(ClaimedJob.From(row));
            }
        }

        return new ClaimJobsResponse(jobs, horizon);
    }
}

/// <summary>One row of the claim scan; the horizon sentinel row carries a null <see cref="JobId"/>.</summary>
[DbProjection]
internal sealed class ClaimJobsRow : IClaimColumns
{
    public long? JobId { get; init; }
    public JobRef? JobRef { get; init; }
    public JobKind? JobKindCode { get; init; }
    public int? DefinitionId { get; init; }
    public long? ParentJobId { get; init; }
    public int? TenantId { get; init; }
    public string? CorrelationKey { get; init; }
    public string? ConcurrencyKey { get; init; }
    public byte? InputFormatId { get; init; }
    public byte[]? Input { get; init; }
    public EventRecording? EventRecordingCode { get; init; }
    public long? LaneId { get; init; }
    public JobPriority? JobPriorityCode { get; init; }
    public DateTime? NextRunAtUtc { get; init; }
    public long? ExecutionNumber { get; init; }
    public int? FailureCount { get; init; }
    public DateTime? CreatedAtUtc { get; init; }
    public DateTime? DbNowUtc { get; init; }
    public DateTime? NextReadyAtUtc { get; init; }

    public ClaimJobsRow(
        long? JobId,
        JobRef? JobRef,
        JobKind? JobKindCode,
        int? DefinitionId,
        long? ParentJobId,
        int? TenantId,
        string? CorrelationKey,
        string? ConcurrencyKey,
        byte? InputFormatId,
        byte[]? Input,
        EventRecording? EventRecordingCode,
        long? LaneId,
        JobPriority? JobPriorityCode,
        DateTime? NextRunAtUtc,
        long? ExecutionNumber,
        int? FailureCount,
        DateTime? CreatedAtUtc,
        DateTime? DbNowUtc,
        DateTime? NextReadyAtUtc
    )
    {
        this.JobId = JobId;
        this.JobRef = JobRef;
        this.JobKindCode = JobKindCode;
        this.DefinitionId = DefinitionId;
        this.ParentJobId = ParentJobId;
        this.TenantId = TenantId;
        this.CorrelationKey = CorrelationKey;
        this.ConcurrencyKey = ConcurrencyKey;
        this.InputFormatId = InputFormatId;
        this.Input = Input;
        this.EventRecordingCode = EventRecordingCode;
        this.LaneId = LaneId;
        this.JobPriorityCode = JobPriorityCode;
        this.NextRunAtUtc = NextRunAtUtc;
        this.ExecutionNumber = ExecutionNumber;
        this.FailureCount = FailureCount;
        this.CreatedAtUtc = CreatedAtUtc;
        this.DbNowUtc = DbNowUtc;
        this.NextReadyAtUtc = NextReadyAtUtc;
    }
}
