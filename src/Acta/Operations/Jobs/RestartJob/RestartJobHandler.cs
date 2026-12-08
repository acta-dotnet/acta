namespace Acta;

/// <summary><see cref="IJobs.RestartAsync"/>: reruns a job that is not executing; a recurring job's slot with no firing outstanding returns to Idle instead.</summary>
internal sealed class RestartJobHandler(GetJobIdHandler getJobId, IDbSession session, WorkerWakeupPublisher wakeup)
{
    public async Task<RestartJobResponse> HandleAsync(RestartJobCommand command, CancellationToken ct)
    {
        if (await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId })
        {
            return new RestartJobResponse(0, ControlAction.NotFound, null, null);
        }

        var input = JobControl.Operator(command.ReasonMessage, command.Actor, command.ExpectedVersion);
        var row = await RestartAsync(jobId, input, null, ct);
        await JobControl.WakeIfReadyAsync(wakeup, row.Action, row.Status, ct);
        return new RestartJobResponse(jobId, row.Action, row.Status, row.Version);
    }

    /// <summary>One <c>restart_job</c> call by id at <paramref name="nextRunAtUtc"/>, or now when null: no lookup, no wake.</summary>
    internal Task<RestartJobRow> RestartAsync(long jobId, JobControlInput input, DateTime? nextRunAtUtc, CancellationToken ct) =>
        session.ExecuteOneAsync(
            new StoreCommand("RestartJob"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                JobControl.BindEvent(cmd, session.Dialect, input);
                cmd.Add(session.Dialect, ActaSchema.JobState.NextRunAtUtc, nextRunAtUtc);
                JobControl.BindExpectedVersion(cmd, session.Dialect, input);
            },
            DbProjectionResolver.Resolve<RestartJobRow>(),
            ct
        );
}

/// <summary>The (action, status_code, version) row a restart answers.</summary>
[DbProjection]
internal sealed class RestartJobRow
{
    public readonly ControlAction Action;
    public readonly JobStatusCode? Status;
    public readonly long? Version;

    public RestartJobRow(ControlAction Action, JobStatusCode? Status, long? Version)
    {
        this.Action = Action;
        this.Status = Status;
        this.Version = Version;
    }
}
