using System.Globalization;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Moves a table's identity past a planted id once, so the rows a spec creates next carry ids with more digits than any
/// count, status, execution number or date part, and a stray id in stored text cannot pass for another number. On SQLite
/// a class's own schema is the run's shared one, so the run's later rows start past it too, which every spec reads from
/// the database anyway. An identity that already hands out ids past it, as one counting down from a large number does,
/// is left as it is: moving it back would hand out an id a row already holds. SQL Server's job ids, drawn in ranges, move
/// their sequence, which numbers the ids inside every range.
/// </summary>
internal static class PlantedIds
{
    public static Task PlantAsync(IDbSession db, string table, string idColumn, long plantedId, CancellationToken ct)
    {
        var ranged = ActaEntitySchema.Entities.Single(e => e.TableName == table).Column(idColumn).IdentityRanged;
        return TestDdl.RunAsync(() =>
            db.Provider switch
            {
                DbProvider.Postgres => RestartAsync(db, table, idColumn, plantedId, ct),
                DbProvider.SqlServer when ranged => db.ExecuteRawAsync(
                    $"IF (SELECT CAST(current_value AS BIGINT) FROM sys.sequences WHERE object_id = OBJECT_ID(N'{{schema}}.{table}_{idColumn}_seq')) < {plantedId} "
                        + $"ALTER SEQUENCE {{schema}}.{table}_{idColumn}_seq RESTART WITH {plantedId}",
                    ct
                ),
                DbProvider.SqlServer => db.ExecuteRawAsync(
                    $"IF IDENT_CURRENT('{{schema}}.{table}') < {plantedId} DBCC CHECKIDENT ('{{schema}}.{table}', RESEED, {plantedId})",
                    ct
                ),
                _ => db.ExecuteRawAsync(
                    $"INSERT INTO sqlite_sequence (name, seq) SELECT '{{schema}}_{table}', 0 "
                        + $"WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = '{{schema}}_{table}'); "
                        + $"UPDATE sqlite_sequence SET seq = MAX(seq, {plantedId}) WHERE name = '{{schema}}_{table}'",
                    ct
                ),
            }
        );
    }

    /// <summary>
    /// Restarts the identity rather than setting its sequence: a cached identity hands out the ids it reserved before a
    /// setval, on CockroachDB for every session of the node, while a restart drops them there and on PostgreSQL. The
    /// restart runs outside a transaction: CockroachDB ended an explicit one around it before its commit.
    /// </summary>
    private static Task<int> RestartAsync(IDbSession db, string table, string idColumn, long plantedId, CancellationToken ct) =>
        db.RunWithRetryAsync(
            async token =>
            {
                await using var connection = await db.OpenConnectionAsync(token);
                await using var cmd = connection.CreateCommand();
                cmd.CommandText =
                    $"SELECT nextval(pg_get_serial_sequence('{db.Qualify(table)}', '{idColumn}')), "
                    + $"(SELECT COALESCE(MAX({idColumn}), 0) FROM {db.Qualify(table)})";
                await using var reader = await cmd.ExecuteReaderAsync(token);
                await reader.ReadAsync(token);
                var (next, highest) = (reader.GetInt64(0), reader.GetInt64(1));
                await reader.CloseAsync();
                if (next >= plantedId)
                {
                    return 0;
                }
                cmd.CommandText =
                    $"ALTER TABLE {db.Qualify(table)} ALTER COLUMN {idColumn} RESTART WITH {Math.Max(plantedId, highest + 1)}";
                return await cmd.ExecuteNonQueryAsync(token);
            },
            ct
        );

    /// <summary>
    /// Whether <paramref name="id"/> has at least the digits of <paramref name="plantedId"/>, as the ids an identity planted
    /// there hands out have, whether it counts up from it or down.
    /// </summary>
    public static bool HasDigitsOf(long id, long plantedId) =>
        id.ToString(CultureInfo.InvariantCulture).Length >= plantedId.ToString(CultureInfo.InvariantCulture).Length;
}
