namespace Acta;

/// <summary>
/// <see cref="IJobs.PurgeAsync"/>: hard-deletes a terminal job with its events and leaves one <c>job.purged</c> tombstone,
/// the operator's reason as its message, whose details snapshot the job's ref, correlation key, and operator, since no
/// event of the job survives to carry them.
/// </summary>
internal sealed class PurgeJobHandler(
    GetJobIdHandler getJobId,
    GetJobHandler getJob,
    GetAlertFloorHandler getAlertFloor,
    IDbSession session,
    ISqlDialect dialect
)
{
    public async Task<PurgeJobResponse> HandleAsync(PurgeJobCommand command, CancellationToken ct)
    {
        if (
            await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId }
            || await getJob.ReadAsync(jobId, ct) is not { } job
        )
        {
            return new PurgeJobResponse(0, ControlAction.NotFound, null);
        }

        // The ref and correlation key never change, so the snapshot read before the purge is the one it deletes.
        var details = EventDetails.Write(("jobRef", job.JobRef.Bare.ToString()), ("correlationKey", job.CorrelationKey));
        var floor = await getAlertFloor.HandleAsync(new GetAlertFloorQuery(JobId: jobId), ct);
        var (floorUtc, floorExecutionNumber, floorEventId) = floor.Floor(DateTime.MaxValue);
        var row = await session.ExecuteOneAsync(
            new StoreCommand("PurgeJob"),
            cmd =>
            {
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Job.JobId, jobId));
                cmd.AddEventFields(
                    dialect,
                    command.ReasonMessage.Truncate(ActaTextLimits.EventMessage),
                    JobControlActor.Operator(command.Actor),
                    details
                );
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Sql.AlertFloorUtc, floorUtc));
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Sql.AlertFloorExecutionNumber, floorExecutionNumber));
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Sql.AlertFloorEventId, floorEventId));
            },
            DbProjectionResolver.Resolve<PurgeJobRow>(),
            ct
        );
        return new PurgeJobResponse(jobId, row.Action, row.Status);
    }
}
