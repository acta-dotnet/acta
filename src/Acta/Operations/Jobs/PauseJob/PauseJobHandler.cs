namespace Acta;

/// <summary><see cref="IJobs.PauseAsync"/>: pauses a claimable job, waking the claim loops when its lane promoted the next member.</summary>
internal sealed class PauseJobHandler(GetJobIdHandler getJobId, IDbSession session, WorkerWakeupPublisher wakeup)
{
    public async Task<PauseJobResponse> HandleAsync(PauseJobCommand command, CancellationToken ct)
    {
        if (await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId })
        {
            return new PauseJobResponse(0, ControlAction.NotFound, null, null);
        }

        var row = await PauseAsync(jobId, JobControl.Operator(command.ReasonMessage, command.Actor, command.ExpectedVersion), ct);
        await JobControl.WakeWorkersIfAsync(wakeup, row.LanePromoted, ct);
        return new PauseJobResponse(jobId, row.Action, row.Status, row.Version);
    }

    /// <summary>One <c>pause_job</c> call by id: no lookup, no wake.</summary>
    internal Task<PauseJobRow> PauseAsync(long jobId, JobControlInput input, CancellationToken ct) =>
        session.ExecuteOneAsync(
            new StoreCommand("PauseJob"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                JobControl.BindEvent(cmd, session.Dialect, input);
                JobControl.BindExpectedVersion(cmd, session.Dialect, input);
            },
            DbProjectionResolver.Resolve<PauseJobRow>(),
            ct
        );
}

/// <summary>The pause routine's row: the outcome, and whether pausing the lane's running member promoted the next one.</summary>
[DbProjection]
internal sealed class PauseJobRow
{
    public readonly ControlAction Action;
    public readonly JobStatusCode? Status;
    public readonly long? Version;
    public readonly bool LanePromoted;

    public PauseJobRow(ControlAction Action, JobStatusCode? Status, long? Version, bool LanePromoted)
    {
        this.Action = Action;
        this.Status = Status;
        this.Version = Version;
        this.LanePromoted = LanePromoted;
    }
}
