namespace Acta;

/// <summary>
/// <see cref="JobsOperations.ResetJobStateAsync"/>: one round trip, which clears nothing unless the attempt still holds
/// the job, and answers the job's reset count after the reset; a server answers the refusal with no row.
/// </summary>
internal sealed class ResetJobStateHandler(IDbSession session)
{
    public async Task<ResetJobStateResponse> HandleAsync(ResetJobStateCommand command, CancellationToken ct)
    {
        var answers = await ExecutionFencedException.TranslateAsync(
            session.ExecuteAsync(
                new StoreCommand("ResetJobState"),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Job.JobId, command.Fence.JobId);
                    cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence.WorkerId);
                },
                static reader => new ResetJobStateResponse(reader.GetInt64(0)),
                ct
            )
        );
        return answers.Count == 1
            ? answers[0]
            : throw new ExecutionFencedException("reset_job_state: the job is no longer executing this attempt.");
    }
}
