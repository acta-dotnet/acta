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
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.NamespaceId, options.NamespaceId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeasedByWorkerId, options.WorkerId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.JobId, jobId));
            },
            DbProjectionResolver.Resolve<ClaimJobRow>(session.LedgerName),
            ct
        );
        return rows.Count == 0 ? ClaimJobResponse.Empty : new ClaimJobResponse(rows.Select(ClaimedJob.From).ToList());
    }
}

/// <summary>The claimed row of a by-id claim: the claim scan's columns, in its order, without the horizon.</summary>
[DbProjection]
internal sealed record ClaimJobRow(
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
    long? LaneId,
    long? ParentJobId,
    int? ScheduleId
) : IClaimColumns;
