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
    public int? DefinitionId { get; init; }
    public long? ExecutionNumber { get; init; }
    public string? IdempotencyKey { get; init; }
    public JobKindCode? JobKindCode { get; init; }
    public string? CorrelationKey { get; init; }
    public string? ConcurrencyKey { get; init; }
    public byte? InputFormatId { get; init; }
    public byte[]? Input { get; init; }
    public DateTime? NextRunAtUtc { get; init; }
    public DateTime? CreatedAtUtc { get; init; }
    public int? FailureCount { get; init; }
    public JobRef? JobRef { get; init; }
    public int? TenantId { get; init; }
    public DateTime? DbNowUtc { get; init; }
    public DateTime? NextReadyAtUtc { get; init; }
    public long? LaneId { get; init; }
    public long? ParentJobId { get; init; }
    public int? ScheduleId { get; init; }

    public ClaimJobsRow(
        long? JobId,
        int? DefinitionId,
        long? ExecutionNumber,
        string? IdempotencyKey,
        JobKindCode? JobKindCode,
        string? CorrelationKey,
        string? ConcurrencyKey,
        byte? InputFormatId,
        byte[]? Input,
        DateTime? NextRunAtUtc,
        DateTime? CreatedAtUtc,
        int? FailureCount,
        JobRef? JobRef,
        int? TenantId,
        DateTime? DbNowUtc,
        DateTime? NextReadyAtUtc,
        long? LaneId,
        long? ParentJobId,
        int? ScheduleId
    )
    {
        this.JobId = JobId;
        this.DefinitionId = DefinitionId;
        this.ExecutionNumber = ExecutionNumber;
        this.IdempotencyKey = IdempotencyKey;
        this.JobKindCode = JobKindCode;
        this.CorrelationKey = CorrelationKey;
        this.ConcurrencyKey = ConcurrencyKey;
        this.InputFormatId = InputFormatId;
        this.Input = Input;
        this.NextRunAtUtc = NextRunAtUtc;
        this.CreatedAtUtc = CreatedAtUtc;
        this.FailureCount = FailureCount;
        this.JobRef = JobRef;
        this.TenantId = TenantId;
        this.DbNowUtc = DbNowUtc;
        this.NextReadyAtUtc = NextReadyAtUtc;
        this.LaneId = LaneId;
        this.ParentJobId = ParentJobId;
        this.ScheduleId = ScheduleId;
    }
}
