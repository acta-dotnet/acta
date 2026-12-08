namespace Acta;

/// <summary>
/// <see cref="IJobs.RescheduleAsync"/>: moves a waiting job's next run, re-arming a paused or suspended one. An Idle
/// permanent slot, or a Paused one with no firing outstanding, takes a manual firing at the instant instead, with the
/// envelope a schedule trigger writes; the routine uses it only then.
/// </summary>
internal sealed class RescheduleJobHandler(GetJobIdHandler getJobId, IDbSession session, WorkerWakeupPublisher wakeup, IActaClock clock)
{
    public async Task<RescheduleJobResponse> HandleAsync(RescheduleJobCommand command, CancellationToken ct)
    {
        if (command.NextRunAtUtc is { } instant)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(instant, DateTime.MinValue, "nextRunAtUtc");
        }

        if (await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId })
        {
            return new RescheduleJobResponse(0, ControlAction.NotFound, null, null);
        }

        var input = JobControl.Operator(command.ReasonMessage, command.Actor, command.ExpectedVersion);
        var envelope = new FiringEnvelope(Guid.CreateVersion7(), FiringEnvelope.ManualKind, await clock.GetUtcNowAsync(ct), []).ToJson();
        var row = await session.ExecuteOneAsync(
            new StoreCommand("RescheduleJob"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.NextRunAtUtc, command.NextRunAtUtc);
                cmd.Add(session.Dialect, ActaSchema.Sql.FiringEnvelope, envelope);
                JobControl.BindEvent(cmd, session.Dialect, input);
                JobControl.BindExpectedVersion(cmd, session.Dialect, input);
            },
            DbProjectionResolver.Resolve<RescheduleJobRow>(),
            ct
        );
        await JobControl.WakeIfReadyAsync(wakeup, row.Action, row.Status, ct);
        return new RescheduleJobResponse(jobId, row.Action, row.Status, row.Version);
    }
}

/// <summary>The (action, status_code, version) row a reschedule answers.</summary>
[DbProjection]
internal sealed class RescheduleJobRow
{
    public readonly ControlAction Action;
    public readonly JobStatusCode? Status;
    public readonly long? Version;

    public RescheduleJobRow(ControlAction Action, JobStatusCode? Status, long? Version)
    {
        this.Action = Action;
        this.Status = Status;
        this.Version = Version;
    }
}
