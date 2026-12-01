namespace Acta;

/// <summary><see cref="OutboxOperations.Source.ReleaseClaimedAsync"/>: one token-CAS release of the named rows.</summary>
internal sealed class ReleaseClaimedOutboxHandler(IDbSession session)
{
    public Task HandleAsync(ReleaseClaimedOutboxCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("ReleaseClaimedOutbox"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.ClaimToken, command.ClaimToken));
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.JobRefs, OutboxJson.IdArray(command.JobRefs)));
            },
            ct
        );
}
