using Acta.Emit.Features.Docs;
using Acta.Emit.Features.Migrations;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Emit;

/// <summary>
/// The provision-script emitter with a delta chained after every shipped migration, in a temp copy of the providers. A
/// SQLite table delta: the emitted script must carry the baseline's and the delta's banner pairs in order and still be
/// double-run safe with one history row per migration. A PostgreSQL delta that redefines a baseline view and routine:
/// schema-pg.sql guards the earlier definitions, and schema-cockroach.sql leaves them out.
/// </summary>
public sealed class ProvisionScriptChainTests : IDisposable
{
    private const string Delta = "M99990101000000_add_widgets";

    private const string FabricatedDelta = $"""
        -- {Delta} (sqlite) delta: fabricated for the emitter chain test.
        CREATE TABLE IF NOT EXISTS {"{{schema}}"}.widgets (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            gadget_name TEXT NOT NULL
        ) STRICT;

        INSERT INTO {"{{schema}}"}.migrations (name)
        VALUES ('{Delta}')
        ON CONFLICT (name) DO NOTHING;
        """;

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"acta-chain-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException) { }
    }

    [Fact]
    public async Task Two_migration_script_carries_ordered_banners_and_double_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        SchemaCommandsTests.CopySql(_tempRoot, path =>
            path.StartsWith("src/Acta/", StringComparison.Ordinal) || path.StartsWith("src/Acta.Sqlite/", StringComparison.Ordinal)
        );
        var shipped = MigrationFiles.Stems(_tempRoot, "sqlite");
        var baseline = shipped[0];
        await File.WriteAllTextAsync(MigrationFiles.PathFor(_tempRoot, "sqlite", Delta), FabricatedDelta, ct);

        var script = ProvisionScriptEmitter.Emit(_tempRoot, "sqlite");

        var banners = new[]
        {
            $"-- ===== BEGIN {baseline} =====",
            $"-- ===== END {baseline} =====",
            $"-- ===== BEGIN {Delta} =====",
            $"-- ===== END {Delta} =====",
        };
        var positions = banners.Select(b => script.IndexOf(b, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, p => Assert.True(p >= 0, "missing banner"));
        Assert.True(positions.SequenceEqual(positions.OrderBy(p => p)), "banners out of order");
        Assert.Contains(
            $"WHERE name NOT IN ({string.Join(", ", shipped.Append(Delta).Select(s => $"'{s}'"))})",
            script,
            StringComparison.Ordinal
        );

        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);
        // Twice on purpose, mirroring the published-script specs: install and upgrade are the same
        // file, and the second pass must stamp nothing new.
        for (var pass = 0; pass < 2; pass++)
        {
            await using var provision = conn.CreateCommand();
            provision.CommandText = script;
            await provision.ExecuteNonQueryAsync(ct);
        }

        await using var probe = conn.CreateCommand();
        probe.CommandText =
            "SELECT (SELECT COUNT(*) FROM main.acta_migrations), "
            + "(SELECT COUNT(*) FROM main.acta_widgets), "
            + "(SELECT COUNT(*) FROM main.acta_jobs)";
        await using var reader = await probe.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(shipped.Count + 1, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(0, reader.GetInt64(2));
    }

    [Fact]
    public async Task An_earlier_definition_is_guarded_on_PostgreSQL_and_left_out_on_CockroachDB()
    {
        var ct = TestContext.Current.CancellationToken;
        SchemaCommandsTests.CopySql(_tempRoot, path =>
            path.StartsWith("src/Acta/", StringComparison.Ordinal) || path.StartsWith("src/Acta.Postgres/", StringComparison.Ordinal)
        );
        var baseline = File.ReadAllText(MigrationFiles.PathFor(_tempRoot, "pg", MigrationFiles.Stems(_tempRoot, "pg")[0]))
            .ReplaceLineEndings("\n");
        // A later migration that repeats a view and a routine as the baseline defines them, as a body-only change would.
        var view = Statement(baseline, "CREATE OR REPLACE VIEW {{schema}}.alerts_view AS\n", ";\n");
        var routine = Statement(baseline, "CREATE OR REPLACE FUNCTION {{schema}}.claim_jobs(", "\n$$;\n");
        await File.WriteAllTextAsync(
            MigrationFiles.PathFor(_tempRoot, "pg", "M99990101000000_redefine_claim"),
            $"-- M99990101000000_redefine_claim (pg) delta: fabricated for the emitter chain test.\n{view}\n{routine}",
            ct
        );

        var pg = ProvisionScriptEmitter.Emit(_tempRoot, "pg");
        Assert.Contains("p.proname = 'claim_jobs'", pg, StringComparison.Ordinal);
        Assert.Contains("IF to_regclass('acta.alerts_view') IS NULL THEN", pg, StringComparison.Ordinal);

        var cockroach = ProvisionScriptEmitter.Emit(_tempRoot, "cockroach");
        Assert.DoesNotContain("$guard$", cockroach, StringComparison.Ordinal);
        Assert.Single(cockroach.Split("\nCREATE OR REPLACE VIEW acta.alerts_view AS\n").Skip(1));
        Assert.Single(cockroach.Split("\nCREATE OR REPLACE FUNCTION acta.claim_jobs(").Skip(1));
        Assert.True(
            cockroach.IndexOf("\nCREATE OR REPLACE FUNCTION acta.claim_jobs(", StringComparison.Ordinal)
                > cockroach.IndexOf("-- ===== BEGIN M99990101000000_redefine_claim =====", StringComparison.Ordinal)
        );

        static string Statement(string sql, string start, string end)
        {
            var from = sql.IndexOf(start, StringComparison.Ordinal);
            return sql[from..(sql.IndexOf(end, from, StringComparison.Ordinal) + end.Length)];
        }
    }
}
