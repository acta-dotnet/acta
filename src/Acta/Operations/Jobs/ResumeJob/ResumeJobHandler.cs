namespace Acta;

/// <summary><see cref="IJobs.ResumeAsync"/>: moves a paused job to Ready, or a recurring job's paused slot with no firing outstanding back to Idle.</summary>
internal sealed class ResumeJobHandler(GetJobIdHandler getJobId, IDbSession session, WorkerWakeupPublisher wakeup)
{
    public async Task<ResumeJobResponse> HandleAsync(ResumeJobCommand command, CancellationToken ct)
    {
        if (await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId })
        {
            return new ResumeJobResponse(0, ControlAction.NotFound, null, null);
        }

        var input = JobControl.Operator(command.ReasonMessage, command.Actor, command.ExpectedVersion);
        var row = await ResumeAsync(jobId, input, ct);
        await JobControl.WakeIfReadyAsync(wakeup, row.Action, row.Status, ct);
        return new ResumeJobResponse(jobId, row.Action, row.Status, row.Version);
    }

    /// <summary>One <c>resume_job</c> call by id: no lookup, no wake.</summary>
    internal Task<ResumeJobRow> ResumeAsync(long jobId, JobControlInput input, CancellationToken ct) =>
        session.ExecuteOneAsync(
            new StoreCommand("ResumeJob"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                JobControl.BindEvent(cmd, session.Dialect, input);
                JobControl.BindExpectedVersion(cmd, session.Dialect, input);
            },
            DbProjectionResolver.Resolve<ResumeJobRow>(),
            ct
        );
}

/// <summary>The (action, status_code, version) row a resume answers.</summary>
[DbProjection]
internal sealed class ResumeJobRow
{
    public readonly ControlAction Action;
    public readonly JobStatusCode? Status;
    public readonly long? Version;

    public ResumeJobRow(ControlAction Action, JobStatusCode? Status, long? Version)
    {
        this.Action = Action;
        this.Status = Status;
        this.Version = Version;
    }
}
