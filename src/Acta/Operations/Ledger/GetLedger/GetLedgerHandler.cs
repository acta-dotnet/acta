using System.Data.Common;

namespace Acta;

/// <summary>
/// <see cref="ILedger.GetAsync"/>: the <c>ledgers</c> row. Without a transaction it answers the registry's copy,
/// and reads and stores one when the registry was never loaded; on a transaction it reads the row and stores nothing,
/// since the transaction may roll back.
/// </summary>
internal sealed class GetLedgerHandler(IDbSession session, LedgerRegistry registry)
{
    public async Task<GetLedgerResponse?> HandleAsync(GetLedgerQuery query, CancellationToken ct)
    {
        if (query.Transaction is { } transaction)
        {
            return (
                await session.ExecuteInTransactionAsync(transaction, new StoreCommand("GetLedger"), static _ => { }, Read, ct)
            ).SingleOrDefault();
        }

        if (registry.Current is { } loaded)
        {
            return loaded.Ledger;
        }

        return registry.Replace(null, await session.QuerySingleAsync("GetLedger", static _ => { }, Read, ct)).Ledger;
    }

    /// <summary>
    /// Refuses <paramref name="given"/> when it is addressed to another ledger, before its identity is used. A bare ref
    /// passes with no read, and so does one addressed to the loaded ledger's name. Any other address is judged by the
    /// host's copy when it has a name, else by the row read once into the copy: a host that loaded before the ledger was
    /// named learns it here. An address the ledger does not answer to throws <see cref="LedgerMismatchException"/>.
    /// </summary>
    public ValueTask CheckAsync<TRef>(TRef given, CancellationToken ct)
        where TRef : struct, IEntityRef
    {
        if (given.Ledger is not { } ledger)
        {
            return ValueTask.CompletedTask;
        }

        var seen = registry.Current;
        return seen is not null && LedgerRegistry.AnswersTo(seen.Ledger, ledger)
            ? ValueTask.CompletedTask
            : RefuseAsync(given, ledger, seen, ct);
    }

    /// <summary>
    /// The host's ledger when it answers to <paramref name="name"/>, else null, judged as <see cref="CheckAsync"/> judges
    /// an address: a copy with no name is read again once.
    /// </summary>
    public async Task<GetLedgerResponse?> FindAsync(string name, CancellationToken ct)
    {
        var seen = registry.Current;
        var row = NamedCopy(seen) ?? await ReloadAsync(seen, ct);
        return LedgerRegistry.AnswersTo(row, name) ? row : null;
    }

    /// <summary>
    /// The copy when it has a name: a ledger's name is written once, from null, so a named copy answers for the row.
    /// </summary>
    private static GetLedgerResponse? NamedCopy(LedgerRegistry.Loaded? seen) =>
        seen?.Ledger is { LedgerName: not null } named ? named : null;

    /// <summary>
    /// Answers the row this call read, which is what its caller judges by: another reader's older row may have won the swap.
    /// </summary>
    private async Task<GetLedgerResponse?> ReloadAsync(LedgerRegistry.Loaded? seen, CancellationToken ct)
    {
        var row = await session.QuerySingleAsync("GetLedger", static _ => { }, Read, ct);
        registry.Replace(seen, row);
        return row;
    }

    private async ValueTask RefuseAsync<TRef>(TRef given, string ledger, LedgerRegistry.Loaded? seen, CancellationToken ct)
        where TRef : struct, IEntityRef
    {
        var row = NamedCopy(seen) ?? await ReloadAsync(seen, ct);
        if (LedgerRegistry.AnswersTo(row, ledger))
        {
            return;
        }

        // The ref is printed bare and its ledger named in words: a handler's failure message is stored, and stored text
        // holds no address.
        var bare = given.ToString()!;
        bare = bare[..bare.IndexOf('@', StringComparison.Ordinal)];
        var database =
            row is null ? "this database has no ledger"
            : row.LedgerName is { } name ? $"this database is ledger '{name}'"
            : "this database's ledger has no name";
        throw new LedgerMismatchException($"{bare} is addressed to ledger '{ledger}', and {database}.");
    }

    /// <summary>
    /// The check a peer makes before its first call: reads the row and throws unless the ledger answers to
    /// <paramref name="name"/>, the name the host registered the peer under. A row that passes becomes the host's copy,
    /// and one that fails is not kept, so no later call answers from it. An unnamed ledger answers to no name, so it
    /// cannot be a peer.
    /// </summary>
    public async Task CheckPeerAsync(string name, CancellationToken ct)
    {
        var row = await session.QuerySingleAsync("GetLedger", static _ => { }, Read, ct);
        if (LedgerRegistry.AnswersTo(row, name))
        {
            registry.Replace(registry.Current, row);
            return;
        }

        var found =
            row is null ? "has no ledger: nothing has deployed there"
            : row.LedgerName is { } own ? $"is ledger '{own}'"
            : "is a ledger with no name: the application that owns it names it at its deploy, with SqlProviderOptions.LedgerName";
        throw new InvalidOperationException(
            $"This host registered a peer ledger '{name}', and its database {found}. Register a peer under its ledger's name."
        );
    }

    /// <summary>
    /// One row of the ledger's columns, in GetLedger's order. A stored name that is not a ledger name throws, so a hand
    /// edit with a typo does not pass in silence.
    /// </summary>
    internal static GetLedgerResponse Read(DbDataReader reader) =>
        new(
            reader.IsDBNull(0) ? null : Named(reader.GetString(0)),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2)
        );

    private static string Named(string value) =>
        NameSyntax.IsLedgerName(value)
            ? value
            : throw new InvalidOperationException(
                $"The ledgers table holds '{value}' in ledger_name, which is not a ledger name (`[a-z](?:[a-z0-9-]{{0,14}}[a-z0-9])?`). Correct the row."
            );
}
