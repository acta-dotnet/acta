namespace Acta;

/// <summary><see cref="ExecutionOperations.ArmOrConsumeJobSleepTimerAsync"/>: one routine call answers the timer's decision.</summary>
internal sealed class ArmOrConsumeJobSleepTimerHandler(IDbSession session)
{
    public Task<ArmOrConsumeJobSleepTimerResponse> HandleAsync(ArmOrConsumeJobSleepTimerCommand command, CancellationToken ct) =>
        ExecutionFencedException.TranslateAsync(
            session.ExecuteOneAsync(
                new StoreCommand("ArmOrConsumeJobSleepTimer"),
                cmd =>
                {
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.JobId, command.Fence.JobId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeasedByWorkerId, command.Fence.WorkerId));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Checkpoint.CheckpointName, command.Name));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.SleepDelaySeconds, command.DelaySeconds));
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.SleepResumeAtUtc, command.ResumeAtUtc));
                },
                DbProjectionResolver.Resolve<ArmOrConsumeJobSleepTimerResponse>(),
                ct
            )
        );
}
