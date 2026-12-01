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
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.JobId, command.Fence.JobId);
                    cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence.WorkerId);
                    cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointName, command.Name);
                    cmd.Add(session.Dialect, ActaSchema.Sql.SleepDelaySeconds, command.DelaySeconds);
                    cmd.Add(session.Dialect, ActaSchema.Sql.SleepResumeAtUtc, command.ResumeAtUtc);
                },
                DbProjectionResolver.Resolve<ArmOrConsumeJobSleepTimerResponse>(),
                ct
            )
        );
}
