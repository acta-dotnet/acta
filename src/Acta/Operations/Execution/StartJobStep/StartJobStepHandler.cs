namespace Acta;

/// <summary><see cref="ExecutionOperations.StartJobStepAsync"/>: one routine call answers the step's decision.</summary>
internal sealed class StartJobStepHandler(IDbSession session)
{
    public Task<StartJobStepResponse> HandleAsync(StartJobStepCommand command, CancellationToken ct) =>
        ExecutionFencedException.TranslateAsync(
            session.ExecuteOneAsync(
                new StoreCommand("StartJobStep", ReturnsPayload: true),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Step.JobId, command.Fence.JobId);
                    cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence.WorkerId);
                    cmd.Add(session.Dialect, ActaSchema.Step.StepName, command.Name);
                    cmd.Add(session.Dialect, ActaSchema.Sql.AtMostOnce, command.AtMostOnce);
                },
                DbProjectionResolver.Resolve<StartJobStepResponse>(),
                ct
            )
        );
}
