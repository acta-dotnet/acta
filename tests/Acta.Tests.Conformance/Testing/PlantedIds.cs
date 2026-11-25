namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Moves a table's identity past a planted id once, so the rows a spec creates next carry ids with more digits than any
/// count, status, execution number or date part, and a stray id in stored text cannot pass for another number. On SQLite
/// a class's own schema is the run's shared one, so the run's later rows start past it too, which every spec reads from
/// the database anyway.
/// </summary>
internal static class PlantedIds
{
    public static Task PlantAsync(IDbSession db, string table, string idColumn, long plantedId, CancellationToken ct) =>
        TestDdl.RunAsync(() =>
            db.ExecuteRawAsync(
                db.Provider switch
                {
                    DbProvider.Postgres => $"SELECT setval(pg_get_serial_sequence('{{schema}}.{table}', '{idColumn}'), "
                        + $"GREATEST({plantedId}, (SELECT COALESCE(MAX({idColumn}), 0) FROM {{schema}}.{table})))",
                    DbProvider.SqlServer =>
                        $"IF IDENT_CURRENT('{{schema}}.{table}') < {plantedId} DBCC CHECKIDENT ('{{schema}}.{table}', RESEED, {plantedId})",
                    _ => $"INSERT INTO sqlite_sequence (name, seq) SELECT '{{schema}}_{table}', 0 "
                        + $"WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = '{{schema}}_{table}'); "
                        + $"UPDATE sqlite_sequence SET seq = MAX(seq, {plantedId}) WHERE name = '{{schema}}_{table}'",
                },
                ct
            )
        );
}
