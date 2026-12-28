using Acta.Postgres;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Schema;

/// <summary>
/// A development start applies to an existing database under any name, and creates a missing one only under a name that is
/// safe in the CREATE DATABASE it writes. Each fact names a database of its own.
/// </summary>
[Collection(SchemaDdlAlone.Name)]
public sealed class PgDatabaseNameSpec : IntegrationSpec<PgConformanceFixture>
{
    private const string SchemaName = "acta";

    [Fact(DisplayName = "A development start applies to an existing database whose name has capitals")]
    public async Task An_existing_database_may_have_any_name()
    {
        SkipUnlessPostgreSql();
        var ct = TestContext.Current.CancellationToken;
        var name = NewName();
        await ExecuteAsync($"CREATE DATABASE \"{name}\"", ct);
        try
        {
            var target = Target(name);

            var applied = await PostgresSchemaMigrator.EnsureDatabaseAndApplyAsync(target, SchemaName, retryAttempts: 1, ct);

            Assert.Equal(SchemaMigrations.Discover(typeof(PostgresMigrations).Assembly).Select(m => m.Name), applied);
        }
        finally
        {
            await ExecuteAsync($"DROP DATABASE \"{name}\" WITH (FORCE)", CancellationToken.None);
        }
    }

    [Fact(DisplayName = "A development start refuses to create a missing database whose name has capitals")]
    public async Task A_missing_database_is_not_created_under_a_name_with_capitals()
    {
        SkipUnlessPostgreSql();
        var ct = TestContext.Current.CancellationToken;
        var name = NewName();

        try
        {
            var refusal = await Assert.ThrowsAsync<ArgumentException>(() =>
                PostgresSchemaMigrator.EnsureDatabaseAndApplyAsync(Target(name), SchemaName, retryAttempts: 1, ct)
            );

            Assert.Contains($"'{name}' does not exist", refusal.Message, StringComparison.Ordinal);
            await using var maintenance = new NpgsqlConnection(Target("postgres"));
            await maintenance.OpenAsync(ct);
            await using var count = new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = @db", maintenance);
            count.Parameters.AddWithValue("db", name);
            Assert.Equal(0L, await count.ExecuteScalarAsync(ct));
        }
        finally
        {
            await ExecuteAsync($"DROP DATABASE IF EXISTS \"{name}\"", CancellationToken.None);
        }
    }

    private static void SkipUnlessPostgreSql() =>
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer != PgServer.PostgreSql,
            "The name check is one code path on every server, and an extra install is slow on the other two."
        );

    private static string NewName() => $"Acta-Test-Scratch-{Guid.NewGuid():N}";

    private string Target(string database) =>
        new NpgsqlConnectionStringBuilder(Schema.ConnectionString) { Database = database, Pooling = false }.ConnectionString;

    private async Task ExecuteAsync(string sql, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(Target("postgres"));
        await conn.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = SchemaMigrations.CommandTimeoutSeconds };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
