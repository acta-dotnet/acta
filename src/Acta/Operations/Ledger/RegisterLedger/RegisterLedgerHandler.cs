using System.Diagnostics.CodeAnalysis;

namespace Acta;

/// <summary>
/// The deploy's first statement: adds the database's ledger row when it has none, names an unnamed one, and writes the
/// display name and description the host configures, every statement on the deploy's own connection. A ledger that
/// needs none of it costs one read and takes no ledger lock. One that needs any is written under the ledger lock and
/// read again under it, so of the deploys that arrive together one finds it unwritten, and
/// <see cref="RegisterLedgerResponse.Existing"/> is what each found.
/// </summary>
internal sealed class RegisterLedgerHandler(IDbSession session, SqlResourceCatalog sql, GetLedgerHandler getLedger)
{
    public async Task<RegisterLedgerResponse> HandleAsync(RegisterLedgerCommand command, CancellationToken ct)
    {
        var existing = await getLedger.HandleAsync(new GetLedgerQuery(command.Transaction), ct);
        if (Settled(existing))
        {
            return new RegisterLedgerResponse(existing, existing);
        }

        // The installer's timeout, which outlasts the lock's own wait.
        var connection = CallerTransaction.RequireOpenConnection(command.Transaction);
        await new AcquireSchemaLockHandler(connection, sql, SchemaMigrations.CommandTimeoutSeconds).HandleAsync(
            new AcquireSchemaLockCommand(command.Transaction, AcquireSchemaLockHandler.LedgerLockKey(session.Schema)),
            ct
        );
        existing = await getLedger.HandleAsync(new GetLedgerQuery(command.Transaction), ct);
        if (Settled(existing))
        {
            return new RegisterLedgerResponse(existing, existing);
        }

        var rows = await session.ExecuteInTransactionAsync(
            command.Transaction,
            new StoreCommand("RegisterLedger"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Ledger.LedgerRef, command.LedgerRef.Value);
                cmd.Add(session.Dialect, ActaSchema.Ledger.LedgerName, command.LedgerName);
                cmd.Add(session.Dialect, ActaSchema.Ledger.DisplayName, command.DisplayName);
                cmd.Add(session.Dialect, ActaSchema.Ledger.Description, command.Description);
            },
            GetLedgerHandler.Read,
            ct
        );
        return new RegisterLedgerResponse(existing, rows.Single());

        // The row exists, has a name or is offered none, and holds the display name and description it is offered.
        bool Settled([NotNullWhen(true)] GetLedgerResponse? ledger) =>
            ledger is not null
            && (ledger.LedgerName is not null || command.LedgerName is null)
            && (command.DisplayName is null || command.DisplayName == ledger.DisplayName)
            && (command.Description is null || command.Description == ledger.Description);
    }
}
