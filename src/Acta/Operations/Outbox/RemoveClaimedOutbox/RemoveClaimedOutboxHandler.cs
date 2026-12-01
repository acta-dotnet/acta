namespace Acta;

/// <summary><see cref="OutboxOperations.Source.RemoveClaimedAsync"/>: one token-CAS delete of the named rows.</summary>
internal sealed class RemoveClaimedOutboxHandler(IDbSession session)
{
    public Task HandleAsync(RemoveClaimedOutboxCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("RemoveClaimedOutbox"),
            cmd =>
            {
                cmd.Add(session.Dialect, OutboxSchema.Sql.ClaimToken, command.ClaimToken);
                cmd.Add(session.Dialect, OutboxSchema.Sql.JobRefs, OutboxJson.IdArray(command.JobRefs));
            },
            ct
        );
}
