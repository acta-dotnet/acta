namespace Acta;

/// <summary><see cref="ExecutionOperations.CompleteExecutionsAsync"/>: one routine call writes the whole batch.</summary>
internal sealed class CompleteExecutionsHandler(IDbSession session)
{
    public async Task<CompleteExecutionsResponse> HandleAsync(CompleteExecutionsCommand command, CancellationToken ct) =>
        new(
            await session.ExecuteAsync(
                new StoreCommand("CompleteExecutions"),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.WorkerId);
                    session.Dialect.BindCompleteExecutions(cmd, command, session.Schema);
                },
                DbProjectionResolver.Resolve<CompleteExecutionsRow>(),
                ct
            )
        );
}
