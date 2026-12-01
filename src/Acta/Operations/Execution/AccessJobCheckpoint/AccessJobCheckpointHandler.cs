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
                    cmd.Add(session.Dialect, ActaSchema.Sql.CheckpointAction, (short)command.Action);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.JobId, command.Fence.JobId);
                    cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence.WorkerId);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointKindCode, command.Kind);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointName, command.Name);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.ValueFormatId, command.ValueFormatId);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.Value, command.Value);
                },
                DbProjectionResolver.Resolve<AccessJobCheckpointResponse>(),
                ct
            )
        );
}
