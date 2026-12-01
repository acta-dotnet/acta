namespace Acta;

/// <summary><see cref="OutboxOperations.Source.RescheduleAsync"/>: one token-CAS statement over the per-row records.</summary>
internal sealed class RescheduleOutboxHandler(IDbSession session)
{
    public Task HandleAsync(RescheduleOutboxCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("RescheduleOutbox"),
            cmd =>
            {
                cmd.Add(session.Dialect, OutboxSchema.Sql.ClaimToken, command.ClaimToken);
                cmd.Add(session.Dialect, OutboxSchema.Sql.RowRecords, OutboxJson.Reschedules(command.Rows));
            },
            ct
        );
}
