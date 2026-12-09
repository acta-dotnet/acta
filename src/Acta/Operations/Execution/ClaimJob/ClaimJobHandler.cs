namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.ClaimJobAsync"/>: claims the Ready job the command names, or delegates to the claim scan
/// with a batch of one when it names none.
/// </summary>
internal sealed class ClaimJobHandler(ClaimJobsHandler claimJobs, IDbSession session)
{
    public async Task<ClaimJobResponse> HandleAsync(ClaimJobCommand command, CancellationToken ct)
    {
        var options = command.Options;
        if (command.JobId is not { } jobId)
        {
            var scanned = await claimJobs.HandleAsync(new ClaimJobsCommand(options with { MaxBatch = 1 }, command.LeaseTtlSeconds), ct);
            return new ClaimJobResponse(scanned.Jobs);
        }

        var rows = await session.ExecuteAsync(
            new StoreCommand("ClaimJob"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.NamespaceId, options.NamespaceId);
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, options.WorkerId);
                cmd.Add(session.Dialect, ActaSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds);
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
            },
            DbProjectionResolver.Resolve<ClaimJobRow>(session.LedgerName),
            ct
        );
        return rows.Count == 0 ? ClaimJobResponse.Empty : new ClaimJobResponse(rows.Select(ClaimedJob.From).ToList());
    }
}

/// <summary>The claimed row of a by-id claim: the claim scan's columns, in its order, without the horizon.</summary>
[DbProjection]
internal sealed class ClaimJobRow : IClaimColumns
{
    public long? JobId { get; init; }
    public JobRef? JobRef { get; init; }
    public JobKindCode? JobKindCode { get; init; }
    public int? DefinitionId { get; init; }
    public long? ParentJobId { get; init; }
    public int? TenantId { get; init; }
    public string? CorrelationKey { get; init; }
    public string? ConcurrencyKey { get; init; }
    public byte? InputFormatId { get; init; }
    public byte[]? Input { get; init; }
    public EventRecordingCode? EventRecordingCode { get; init; }
    public long? LaneId { get; init; }
    public JobPriorityCode? JobPriorityCode { get; init; }
    public DateTime? NextRunAtUtc { get; init; }
    public long? ExecutionNumber { get; init; }
    public int? FailureCount { get; init; }
    public DateTime? CreatedAtUtc { get; init; }
    public DateTime? DbNowUtc { get; init; }

    public ClaimJobRow(
        long? JobId,
        JobRef? JobRef,
        JobKindCode? JobKindCode,
        int? DefinitionId,
        long? ParentJobId,
        int? TenantId,
        string? CorrelationKey,
        string? ConcurrencyKey,
        byte? InputFormatId,
        byte[]? Input,
        EventRecordingCode? EventRecordingCode,
        long? LaneId,
        JobPriorityCode? JobPriorityCode,
        DateTime? NextRunAtUtc,
        long? ExecutionNumber,
        int? FailureCount,
        DateTime? CreatedAtUtc,
        DateTime? DbNowUtc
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
    }
}
