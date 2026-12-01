namespace Acta;

/// <summary><see cref="ExecutionOperations.AccessJobCheckpointAsync"/>: one routine call per checkpoint action, answering exactly one row.</summary>
internal sealed class AccessJobCheckpointHandler(IDbSession session)
{
    public Task<AccessJobCheckpointResponse> HandleAsync(AccessJobCheckpointCommand command, CancellationToken ct) =>
        ExecutionFencedException.TranslateAsync(
            session.ExecuteOneAsync(
                new StoreCommand("AccessJobCheckpoint"),
                cmd =>
                {
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.CheckpointAction, (short)command.Action));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.JobId, command.Fence.JobId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeasedByWorkerId, command.Fence.WorkerId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.CheckpointKindCode, command.Kind));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.CheckpointName, command.Name));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.ValueFormatId, command.ValueFormatId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.Value, command.Value));
                },
                DbProjectionResolver.Resolve<AccessJobCheckpointResponse>(),
                ct
            )
        );
}
