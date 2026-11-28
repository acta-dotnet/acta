namespace Acta;

/// <summary><see cref="ExecutionOperations.ReclaimStuckJobsAsync"/>: one routine call per namespace, its rows folded into the reclaim result.</summary>
internal sealed class ReclaimStuckJobsHandler(IDbSession session, ISqlDialect dialect)
{
    public async Task<ReclaimStuckJobsResponse> HandleAsync(ReclaimStuckJobsCommand command, CancellationToken ct) =>
        Map(
            await session.ExecuteAsync(
                new StoreCommand("ReclaimStuckJobs"),
                cmd =>
                {
                    cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Job.NamespaceId, command.NamespaceId));
                    if (dialect.Provider == DbProvider.Postgres)
                    {
                        cmd.Parameters.Add(
                            dialect.CreateParameter(ActaSchema.Sql.ScheduleLockKey, AdvisoryLockKey.Schedules(session.Schema))
                        );
                    }

                    // Only a start on SQLite releases workers, so only its statement reads them.
                    if (dialect.Provider == DbProvider.Sqlite)
                    {
                        cmd.Parameters.Add(
                            dialect.CreateParameter(ActaSchema.Sql.WorkerIdsJson, DbParams.JsonIdArray(command.ReleasedWorkerIds))
                        );
                    }
                },
                DbProjectionResolver.Resolve<ReclaimStuckJobsRow>(),
                ct
            )
        );

    /// <summary>Folds the reclaim rows into counts plus the Failed children.</summary>
    private static ReclaimStuckJobsResponse Map(IReadOnlyList<ReclaimStuckJobsRow> rows)
    {
        List<(Guid, long)>? failed = null;
        var repaired = 0;
        foreach (var row in rows)
        {
            if (row.LaneRepaired)
            {
                repaired++;
            }
            else if (row is { ToStatus: JobStatusCode.Failed, ParentJobId: { } parentId, JobRef: { } jobRef })
            {
                (failed ??= []).Add((jobRef, parentId));
            }
        }

        return new ReclaimStuckJobsResponse(rows.Count - repaired, failed ?? (IReadOnlyList<(Guid, long)>)[], repaired);
    }
}
