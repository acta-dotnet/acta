namespace Acta;

/// <summary><see cref="WorkersOperations.ExtendWorkerLeasesAsync"/>: one round trip.</summary>
internal sealed class ExtendWorkerLeasesHandler(IDbSession session)
{
    public async Task<ExtendWorkerLeasesResponse> HandleAsync(ExtendWorkerLeasesCommand command, CancellationToken ct)
    {
        var rows = await session.ExecuteAsync(
            new StoreCommand("ExtendWorkerLeases"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeasedByWorkerId, command.WorkerId));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds));
                cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.Draining, command.Draining));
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
internal readonly record struct ExtendWorkerLeasesRow(
    long? JobId,
    long? ExecutionNumber,
    Guid? HoldToken,
    bool Renewed,
    DateTime? DefinitionsModifiedAtUtc,
    bool RecoveryClaimed = false
);
