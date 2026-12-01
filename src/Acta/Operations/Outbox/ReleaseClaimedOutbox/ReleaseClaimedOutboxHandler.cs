namespace Acta;

/// <summary><see cref="OutboxOperations.Source.ReleaseClaimedAsync"/>: one token-CAS release of the named rows.</summary>
internal sealed class ReleaseClaimedOutboxHandler(IDbSession session)
{
    public Task HandleAsync(ReleaseClaimedOutboxCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("ReleaseClaimedOutbox"),
            cmd =>
            {
                cmd.Add(session.Dialect, OutboxSchema.Sql.ClaimToken, command.ClaimToken);
                cmd.Add(session.Dialect, OutboxSchema.Sql.JobRefs, OutboxJson.IdArray(command.JobRefs));
            },
            ct
        );
}
