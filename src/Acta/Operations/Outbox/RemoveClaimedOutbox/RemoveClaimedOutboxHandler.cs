namespace Acta;

/// <summary><see cref="OutboxOperations.Source.RemoveClaimedAsync"/>: one token-CAS delete of the named rows.</summary>
internal sealed class RemoveClaimedOutboxHandler(IDbSession session)
{
    public Task HandleAsync(RemoveClaimedOutboxCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("RemoveClaimedOutbox"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.ClaimToken, command.ClaimToken));
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.JobRefs, OutboxJson.IdArray(command.JobRefs)));
            },
            ct
        );
}
