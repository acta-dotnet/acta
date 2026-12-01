namespace Acta;

/// <summary><see cref="SignalsOperations.WaitJobSignalAsync"/>: one routine call answering the wait decision.</summary>
internal sealed class WaitJobSignalHandler(IDbSession session)
{
    public Task<WaitJobSignalResponse> HandleAsync(WaitJobSignalCommand command, CancellationToken ct) =>
        ExecutionFencedException.TranslateAsync(
            session.ExecuteOneAsync(
                new StoreCommand("WaitJobSignal"),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.JobId, command.Fence.JobId);
                    cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence.WorkerId);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointKindCode, command.Kind);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointName, command.Name);
                    cmd.Add(session.Dialect, ActaSchema.Sql.WaitTimeoutSeconds, command.TimeoutSeconds);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.DueAtUtc, command.DueAtUtc);
                },
                DbProjectionResolver.Resolve<WaitJobSignalResponse>(),
                ct
            )
        );
}
