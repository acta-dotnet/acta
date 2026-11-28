using System.Globalization;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Moves a table's identity past a planted id once, so the rows a spec creates next carry ids with more digits than any
/// count, status, execution number or date part, and a stray id in stored text cannot pass for another number. On SQLite
/// a class's own schema is the run's shared one, so the run's later rows start past it too, which every spec reads from
/// the database anyway. An identity that already hands out ids past it, as one counting down from a large number does,
/// is left as it is: moving it back would hand out an id a row already holds.
/// </summary>
internal static class PlantedIds
{
    public static Task PlantAsync(IDbSession db, string table, string idColumn, long plantedId, CancellationToken ct) =>
        TestDdl.RunAsync(() =>
            db.ExecuteRawAsync(
                db.Provider switch
                {
                    DbProvider.Postgres => $"SELECT setval(pg_get_serial_sequence('{{schema}}.{table}', '{idColumn}'), "
                        + $"GREATEST({plantedId}, (SELECT COALESCE(MAX({idColumn}), 0) FROM {{schema}}.{table}))) "
                        + $"WHERE nextval(pg_get_serial_sequence('{{schema}}.{table}', '{idColumn}')) < {plantedId}",
                    DbProvider.SqlServer =>
                        $"IF IDENT_CURRENT('{{schema}}.{table}') < {plantedId} DBCC CHECKIDENT ('{{schema}}.{table}', RESEED, {plantedId})",
                    _ => $"INSERT INTO sqlite_sequence (name, seq) SELECT '{{schema}}_{table}', 0 "
                        + $"WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = '{{schema}}_{table}'); "
                        + $"UPDATE sqlite_sequence SET seq = MAX(seq, {plantedId}) WHERE name = '{{schema}}_{table}'",
                },
                ct
            )
        );

    /// <summary>
    /// Whether <paramref name="id"/> has at least the digits of <paramref name="plantedId"/>, as the ids an identity planted
    /// there hands out have, whether it counts up from it or down.
    /// </summary>
    public static bool HasDigitsOf(long id, long plantedId) =>
        id.ToString(CultureInfo.InvariantCulture).Length >= plantedId.ToString(CultureInfo.InvariantCulture).Length;
}
