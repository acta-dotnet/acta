namespace Acta;

/// <summary><see cref="OutboxOperations.Source.ClaimAsync"/>: one statement claims the batch and returns it.</summary>
internal sealed class ClaimOutboxHandler(IDbSession session)
{
    public async Task<ClaimOutboxResponse> HandleAsync(ClaimOutboxCommand command, CancellationToken ct)
    {
        var claimed = await session.ExecuteAsync(
            new StoreCommand("ClaimOutbox"),
            cmd =>
            {
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.ClaimToken, command.ClaimToken));
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.ClaimBatchSize, command.BatchSize));
                cmd.Parameters.Add(session.Dialect.CreateParameter(OutboxSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds));
            },
            DbProjectionResolver.Resolve<ClaimOutboxRow>(),
            ct
        );

        // RETURNING and OUTPUT carry no order, so the batch is put back in staging order here.
        return new ClaimOutboxResponse([.. claimed.OrderBy(static r => r.Id)]);
    }
}
