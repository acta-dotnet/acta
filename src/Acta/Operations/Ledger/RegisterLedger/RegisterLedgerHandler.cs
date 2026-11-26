namespace Acta;

/// <summary>
/// The deploy's first statement: adds the database's ledger row when it has none and names an unnamed one, every
/// statement on the deploy's own connection. A ledger that needs neither costs one read and no lock.
/// </summary>
internal sealed class RegisterLedgerHandler(IDbSession session, ISqlDialect dialect, SqlResourceCatalog sql, GetLedgerHandler getLedger)
{
    public async Task<RegisterLedgerResponse> HandleAsync(RegisterLedgerCommand command, CancellationToken ct)
    {
        var existing = await getLedger.HandleAsync(new GetLedgerQuery(command.Transaction), ct);
        if (existing is null)
        {
            // The installer's timeout, which outlasts the lock's own wait.
            var connection = CallerTransaction.RequireOpenConnection(command.Transaction);
            await new AcquireSchemaLockHandler(connection, sql, SchemaMigrations.CommandTimeoutSeconds).HandleAsync(
                new AcquireSchemaLockCommand(command.Transaction, AcquireSchemaLockHandler.LedgerLockKey(session.Schema)),
                ct
            );
        }
        else if (existing.LedgerName is not null || command.LedgerName is null)
        {
            return new RegisterLedgerResponse(existing, existing);
        }

        var rows = await session.ExecuteInTransactionAsync(
            command.Transaction,
            new StoreCommand("RegisterLedger"),
            cmd =>
            {
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Ledger.LedgerRef, command.LedgerRef.Value));
                cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Ledger.LedgerName, command.LedgerName));
            },
            GetLedgerHandler.Read,
            ct
        );
        return new RegisterLedgerResponse(existing, rows.Single());
    }
}
