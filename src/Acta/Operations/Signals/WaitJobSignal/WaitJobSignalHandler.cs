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
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.JobId, command.Fence.JobId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeasedByWorkerId, command.Fence.WorkerId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.CheckpointKindCode, command.Kind));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.CheckpointName, command.Name));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.WaitTimeoutSeconds, command.TimeoutSeconds));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.WaitDueAtUtc, command.DueAtUtc));
                },
                DbProjectionResolver.Resolve<WaitJobSignalResponse>(),
                ct
            )
        );
}
