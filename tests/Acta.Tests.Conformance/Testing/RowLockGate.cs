using System.Data.Common;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Locks one row by its key on a transaction of its own, so a spec can stop an operation at the row it locks next and let
/// it go by ending the transaction. SQLite runs one writer at a time, so no operation waits there on a row.
/// </summary>
internal static class RowLockGate
{
    /// <summary>Begins a transaction on <paramref name="connection"/> that holds the row until the caller ends it.</summary>
    public static async Task<DbTransaction> HoldAsync(
        IDbSession db,
        DbConnection connection,
        string table,
        string key,
        long id,
        CancellationToken ct
    )
    {
        var transaction = await connection.BeginTransactionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            db.Provider == DbProvider.SqlServer
                ? $"SELECT {key} FROM {db.Qualify(table)} WITH (UPDLOCK, ROWLOCK) WHERE {key} = {id}"
                : $"SELECT {key} FROM {db.Qualify(table)} WHERE {key} = {id} FOR UPDATE";
        Assert.NotNull(await cmd.ExecuteScalarAsync(ct));
        return transaction;
    }
}
