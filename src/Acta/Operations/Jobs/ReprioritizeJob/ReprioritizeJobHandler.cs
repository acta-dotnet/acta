namespace Acta;

/// <summary><see cref="IJobs.ReprioritizeAsync"/>: changes a non-terminal job's claim priority.</summary>
internal sealed class ReprioritizeJobHandler(GetJobIdHandler getJobId, IDbSession session, WorkerWakeupPublisher wakeup)
{
    public async Task<ReprioritizeJobResponse> HandleAsync(ReprioritizeJobCommand command, CancellationToken ct)
    {
        RequireBand(command.Priority);

        if (await getJobId.HandleAsync(new GetJobIdQuery(command.Job), ct) is not { JobId: var jobId })
        {
            return new ReprioritizeJobResponse(0, ControlAction.NotFound, null, null);
        }

        var input = JobControl.Operator(command.ReasonMessage, command.Actor, command.ExpectedVersion);
        var row = await session.ExecuteOneAsync(
            new StoreCommand("ReprioritizeJob"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                cmd.Add(session.Dialect, ActaSchema.JobState.JobPriorityCode, command.Priority);
                JobControl.BindEvent(cmd, session.Dialect, input);
                JobControl.BindExpectedVersion(cmd, session.Dialect, input);
            },
            DbProjectionResolver.Resolve<ReprioritizeJobRow>(),
            ct
        );
        await JobControl.WakeIfReadyAsync(wakeup, row.Action, row.Status, ct);
        return new ReprioritizeJobResponse(jobId, row.Action, row.Status, row.Version);
    }

    // No claim reads a priority that is not a band, so the job would be stored and never run.
    private static void RequireBand(JobPriorityCode priority)
    {
        if (!priority.IsSpecified)
        {
            throw new ArgumentOutOfRangeException(nameof(priority), priority, "Priority is not a priority band.");
        }
    }
}

/// <summary>The (action, status_code, version) row a reprioritize answers.</summary>
[DbProjection]
internal sealed class ReprioritizeJobRow
{
    public readonly ControlAction Action;
    public readonly JobStatusCode? Status;
    public readonly long? Version;

    public ReprioritizeJobRow(ControlAction Action, JobStatusCode? Status, long? Version)
    {
        this.Action = Action;
        this.Status = Status;
        this.Version = Version;
    }
}
