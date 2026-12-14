namespace Acta;

/// <summary><see cref="ExecutionOperations.RecordJobStepAsync"/>: one routine call records the outcome and answers its decision.</summary>
internal sealed class RecordJobStepHandler(IDbSession session)
{
    public Task<RecordJobStepResponse> HandleAsync(RecordJobStepCommand command, CancellationToken ct) =>
        ExecutionFencedException.TranslateAsync(
            session.ExecuteOneAsync(
                new StoreCommand("RecordJobStep"),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Step.JobId, command.Fence.JobId);
                    cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber);
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence.WorkerId);
                    cmd.Add(session.Dialect, ActaSchema.Step.StepName, command.Name);
                    cmd.Add(session.Dialect, ActaSchema.Sql.StepSucceeded, command.Succeeded);
                    cmd.Add(session.Dialect, ActaSchema.Step.ResultFormatId, command.ResultFormatId);
                    cmd.Add(session.Dialect, ActaSchema.Step.Result, command.Result);
                    cmd.Add(session.Dialect, ActaSchema.Step.FailureMessage, command.FailureMessage);
                    cmd.Add(session.Dialect, ActaSchema.Step.Version, command.ExpectedVersion);
                    cmd.Add(session.Dialect, ActaSchema.Sql.StepResetCount, command.ResetCount);
                },
                DbProjectionResolver.Resolve<RecordJobStepResponse>(),
                ct
            )
        );
}
