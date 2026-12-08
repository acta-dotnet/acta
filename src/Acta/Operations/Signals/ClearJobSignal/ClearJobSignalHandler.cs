namespace Acta;

/// <summary>
/// The operator clear behind <c>IJobs.ClearSignalAsync</c>: canonicalizes the name, resolves the job, refuses a system job,
/// and deletes the signal's checkpoint in one round trip while the job is finished or a permanent job between firings.
/// </summary>
internal sealed class ClearJobSignalHandler(IDbSession session, GetJobHandler getJob)
{
    public async Task<ClearJobSignalResponse> HandleAsync(ClearJobSignalCommand command, CancellationToken ct)
    {
        var name = NameSyntax.Canonicalize(command.Name, "name", NameSyntax.ExtendedMaxLength, reserveSystem: true);
        if (await getJob.HandleAsync(new GetJobQuery(command.Job), ct) is not { JobId: var jobId } job)
        {
            return new ClearJobSignalResponse(0, ControlAction.NotFound, null);
        }

        // A system job's signals are commands it has yet to apply, such as the operator requeues and discards parked on
        // sys.outbox, so a clear would drop one unapplied.
        if (NameSyntax.StartsWithSystemPrefix(job.JobName))
        {
            return new ClearJobSignalResponse(jobId, ControlAction.Rejected, job.Status, "system-job");
        }

        var input = JobControl.Operator($"Signal '{name}' cleared.", command.Actor);
        var row = await session.ExecuteOneAsync(
            new StoreCommand("ClearJobSignal"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointName, name);
                JobControl.BindEvent(cmd, session.Dialect, input);
            },
            DbProjectionResolver.Resolve<ClearJobSignalRow>(),
            ct
        );

        // A live job is the store's one refusal: it may be reading the signal, so only a job that is done with it forgets it.
        return new ClearJobSignalResponse(jobId, row.Action, row.Status, row.Action == ControlAction.Rejected ? "job-not-finished" : null);
    }
}

/// <summary>The (action, status_code) row a clear answers; it carries no version.</summary>
[DbProjection]
internal sealed class ClearJobSignalRow
{
    public readonly ControlAction Action;
    public readonly JobStatusCode? Status;

    public ClearJobSignalRow(ControlAction Action, JobStatusCode? Status)
    {
        this.Action = Action;
        this.Status = Status;
    }
}
