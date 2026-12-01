namespace Acta;

/// <summary><see cref="ExecutionOperations.ReclaimStuckJobsAsync"/>: one routine call, one batch, its rows folded into the reclaim result.</summary>
internal sealed class ReclaimStuckJobsHandler(IDbSession session)
{
    public async Task<ReclaimStuckJobsResponse> HandleAsync(ReclaimStuckJobsCommand command, CancellationToken ct) =>
        Map(
            await session.ExecuteAsync(
                new StoreCommand("ReclaimStuckJobs"),
                cmd =>
                {
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Job.NamespaceId, command.NamespaceId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.ReclaimBatchSize, ReclaimStuckJobsCommand.BatchSize));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.ReclaimAfterWorkerId, command.After.WorkerId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.ReclaimAfterJobId, command.After.JobId));
                    if (session.Dialect.Provider == DbProvider.Postgres)
                    {
                        cmd.Parameters.Add(
                            session.Dialect.CreateParameter(ActaSchema.Sql.ScheduleLockKey, AdvisoryLockKey.Schedules(session.Schema))
                        );
                    }

                    // Only a start on SQLite releases workers, so only its statement reads them.
                    if (session.Dialect.Provider == DbProvider.Sqlite)
                    {
                        cmd.Parameters.Add(
                            session.Dialect.CreateParameter(ActaSchema.Sql.WorkerIdsJson, DbParams.JsonIdArray(command.ReleasedWorkerIds))
                        );
                    }
                },
                DbProjectionResolver.Resolve<ReclaimStuckJobsRow>(),
                ct
            )
        );

    /// <summary>Folds the reclaim rows into counts, the Failed children and the cursor.</summary>
    private static ReclaimStuckJobsResponse Map(IReadOnlyList<ReclaimStuckJobsRow> rows)
    {
        List<(Guid, long)>? failed = null;
        var reclaimed = 0;
        var repaired = 0;
        ReclaimCursor? next = null;
        foreach (var row in rows)
        {
            if (row.AfterWorkerId is { } workerId)
            {
                next = new ReclaimCursor(workerId, row.JobId);
            }
            else if (row.LaneRepaired)
            {
                repaired++;
            }
            else
            {
                reclaimed++;
                if (row is { ToStatus: JobStatusCode.Failed, ParentJobId: { } parentId, JobRef: { } jobRef })
                {
                    (failed ??= []).Add((jobRef, parentId));
                }
            }
        }

        return new ReclaimStuckJobsResponse(reclaimed, failed ?? (IReadOnlyList<(Guid, long)>)[], repaired, next);
    }
}

/// <summary>
/// One row returned by the reclaim routine: a reclaimed lease; with <see cref="LaneRepaired"/> the released Blocked
/// member of a stranded lane; or, with <see cref="AfterWorkerId"/> and no status, the last row a full batch read, which
/// is the cursor.
/// </summary>
[DbProjection]
internal readonly record struct ReclaimStuckJobsRow(
    long JobId,
    JobStatusCode? ToStatus,
    long? ParentJobId,
    Guid? JobRef,
    bool LaneRepaired,
    int? AfterWorkerId
);
