namespace Acta;

/// <summary><see cref="OutboxOperations.Source.RescheduleAsync"/>: one token-CAS statement over the per-row records.</summary>
internal sealed class RescheduleOutboxHandler(IDbSession session)
{
    public Task HandleAsync(RescheduleOutboxCommand command, CancellationToken ct) =>
        session.ExecuteAsync(
            new StoreCommand("RescheduleOutbox"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.ClaimToken, command.ClaimToken));
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.RowRecords, OutboxJson.Reschedules(command.Rows)));
            },
            ct
        );
}
