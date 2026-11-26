using System.Data.Common;

namespace Acta;

/// <summary>
/// <see cref="ILedger.GetAsync"/>: the newest <c>ledgers</c> row. Without a transaction it answers the registry's copy,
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
    /// One row of the ledger's columns, in GetLedger's order. A stored name or alias that is not a ledger name throws, so
    /// a hand edit with a typo does not pass in silence.
    /// </summary>
    internal static GetLedgerResponse Read(DbDataReader reader) =>
        new(
            new LedgerRef(reader.GetGuid(0)),
            reader.IsDBNull(1) ? null : Named(reader.GetString(1), "ledger_name"),
            reader.IsDBNull(2)
                ? []
                :
                [
                    .. reader
                        .GetString(2)
                        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(alias => Named(alias, "ledger_aliases")),
                ],
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetDateTimeUtc(5)
        );

    private static string Named(string value, string column) =>
        NameSyntax.IsLedgerName(value)
            ? value
            : throw new InvalidOperationException(
                $"The ledgers table holds '{value}' in {column}, which is not a ledger name (`[a-z][a-z0-9]{{0,7}}`). Correct the row."
            );
}
