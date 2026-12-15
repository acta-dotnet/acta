namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Splits a table into ranges on CockroachDB, as it splits one by size or load, so a lock-order spec covers locks that reach
/// several ranges at once. Every other server keeps a table in one piece, and the call does nothing there.
/// </summary>
internal static class CockroachRanges
{
    /// <summary>Starts a new range of <paramref name="table"/> at each key in <paramref name="ids"/>.</summary>
    public static Task SplitAsync(IDbSession db, string table, IReadOnlyList<long> ids, CancellationToken ct) =>
        RunAsync(db, [$"ALTER TABLE {db.Qualify(table)} SPLIT AT VALUES {string.Join(", ", ids.Select(id => $"({id})"))}"], ct);

    /// <summary>
    /// Starts a new range at each of <paramref name="indexes"/>, whose first column is a number, so a write reaches the row
    /// and its index entries in different ranges, as it does in a large table.
    /// </summary>
    public static Task SplitIndexesAsync(IDbSession db, string table, IReadOnlyList<string> indexes, CancellationToken ct) =>
        RunAsync(db, [.. indexes.Select(index => $"ALTER INDEX {db.Qualify(table)}@{index} SPLIT AT VALUES (0)")], ct);

    private static async Task RunAsync(IDbSession db, IReadOnlyList<string> statements, CancellationToken ct)
    {
        if (db.Provider != DbProvider.Postgres || IntegrationConfig.PostgresServer != PgServer.CockroachDb)
        {
            return;
        }
        await using var connection = await db.OpenConnectionAsync(ct);
        foreach (var statement in statements)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = statement;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }
}
