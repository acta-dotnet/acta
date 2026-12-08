namespace Acta;

/// <summary><see cref="WorkersOperations.ExtendWorkerLeasesAsync"/>: one round trip.</summary>
internal sealed class ExtendWorkerLeasesHandler(IDbSession session)
{
    public async Task<ExtendWorkerLeasesResponse> HandleAsync(ExtendWorkerLeasesCommand command, CancellationToken ct)
    {
        var rows = await session.ExecuteAsync(
            new StoreCommand("ExtendWorkerLeases", AppendResultSets: true),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.WorkerId);
                cmd.Add(session.Dialect, ActaSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds);
                cmd.Add(session.Dialect, ActaSchema.Sql.Draining, command.Draining);
                session.Dialect.BindHeldLeases(cmd, command.Executions, command.Locks);
                // Last: PostgreSQL routine arguments are positional and this one ends extend_worker_leases' list.
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(
                        new DbParameterSpec("p_recovery_interval_seconds", command.RecoveryIntervalSeconds, DbKind.Int32)
                    )
                );
            },
            DbProjectionResolver.Resolve<ExtendWorkerLeasesRow>(),
            ct
        );

        List<ExtendWorkerLeasesLease> leases = [];
        List<Guid> renewedHoldTokens = [];
        DateTime? definitionsModifiedAtUtc = null;
        var recoveryClaimed = false;
        foreach (var row in rows)
        {
            if (row.JobId is { } jobId)
            {
                leases.Add(new ExtendWorkerLeasesLease(jobId, row.ExecutionNumber!.Value, row.Renewed));
            }
            else if (row.HoldToken is { } holdToken)
            {
                renewedHoldTokens.Add(holdToken);
            }
            else
            {
                definitionsModifiedAtUtc = row.DefinitionsModifiedAtUtc;
                recoveryClaimed = row.RecoveryClaimed;
            }
        }

        return new ExtendWorkerLeasesResponse(leases, renewedHoldTokens, definitionsModifiedAtUtc, recoveryClaimed);
    }
}

/// <summary>
/// One row of a lease renewal: a held execution this worker still leases, <see cref="Renewed"/> false when another
/// transaction held the row; a lock hold it renewed, by <see cref="HoldToken"/>; or the row with neither, carrying the
/// namespace's newest definition change and whether this call took the namespace's recovery pass.
/// </summary>
internal readonly struct ExtendWorkerLeasesRow
{
    public readonly long? JobId;
    public readonly long? ExecutionNumber;
    public readonly Guid? HoldToken;
    public readonly bool Renewed;
    public readonly DateTime? DefinitionsModifiedAtUtc;
    public readonly bool RecoveryClaimed;

    public ExtendWorkerLeasesRow(
        long? JobId,
        long? ExecutionNumber,
        Guid? HoldToken,
        bool Renewed,
        DateTime? DefinitionsModifiedAtUtc,
        bool RecoveryClaimed = false
    )
    {
        this.JobId = JobId;
        this.ExecutionNumber = ExecutionNumber;
        this.HoldToken = HoldToken;
        this.Renewed = Renewed;
        this.DefinitionsModifiedAtUtc = DefinitionsModifiedAtUtc;
        this.RecoveryClaimed = RecoveryClaimed;
    }
}
