namespace Acta;

/// <summary><see cref="OutboxOperations.Source.QuarantineAsync"/>: one token-CAS statement over the per-row records.</summary>
internal sealed class QuarantineOutboxHandler(IDbSession session)
{
    public Task HandleAsync(QuarantineOutboxCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("QuarantineOutbox"),
            cmd =>
            {
                cmd.Add(session.Dialect, OutboxSchema.Sql.ClaimToken, command.ClaimToken);
                cmd.Add(session.Dialect, OutboxSchema.Sql.RowRecords, OutboxJson.Quarantines(command.Rows));
            },
            ct
        );
}
