namespace Acta;

/// <summary><see cref="OutboxOperations.Source.DiscardQuarantinedAsync"/>: one statement answering the ids it discarded.</summary>
internal sealed class DiscardQuarantinedOutboxHandler(IDbSession session)
{
    public async Task<DiscardQuarantinedOutboxResponse> HandleAsync(DiscardQuarantinedOutboxCommand command, CancellationToken ct)
    {
        var affected = await session.ExecuteAsync(
            new StoreCommand("DiscardQuarantinedOutbox"),
            cmd =>
                cmd.Parameters.Add(
                    session.Dialect.CreateParameter(OutboxSchema.Sql.JobRefsOptional, OutboxJson.OptionalIdArray(command.JobRefs))
                ),
            DbProjectionResolver.Resolve<DiscardQuarantinedOutboxRow>(),
            ct
        );
        return new DiscardQuarantinedOutboxResponse([.. affected.Select(static row => row.JobRef)]);
    }
}
