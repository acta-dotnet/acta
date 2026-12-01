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
                    cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Sql.LeasedByWorkerId, command.WorkerId));
                    session.Dialect.BindCompleteExecutions(cmd, command, session.Schema);
                },
                DbProjectionResolver.Resolve<CompleteExecutionsRow>(),
                ct
            )
        );
}
