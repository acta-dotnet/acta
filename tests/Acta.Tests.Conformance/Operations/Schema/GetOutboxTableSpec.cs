using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schema;

/// <summary>
/// Conformance for <c>GetOutboxTable</c>: the outbox install's probe, which decides whether the install runs the CREATE. Only
/// a table counts, so another kind of object with the name fails that CREATE instead of reading as the table.
/// </summary>
[ConformanceSpec(
    "get-outbox-table.tables-only",
    "The outbox install's probe finds a table and nothing else",
    Area = "Schema",
    Contract = "GetOutboxTable returns Exists for a table only (never missing or a view) and IsComplete only when every outbox index and setting exists."
)]
[Collection(SchemaDdlAlone.Name)]
public sealed class GetOutboxTableSpec : IntegrationSpec<ConformanceFixture>
{
    private const int TimeoutSeconds = 30;
    private const string Table = "acta_outbox";

    [Fact(DisplayName = "A missing name is not found, and a bare table is found as incomplete until its outbox indexes exist")]
    public async Task Finds_the_table_once_it_exists()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var probe = await Fixture.CreateHistoryProbeAsync(history: null);

        var missing = await FindAsync(probe, ct);
        Assert.False(missing.Exists);
        Assert.False(missing.IsComplete);

        await ExecuteAsync(probe, $"CREATE TABLE {OutboxIdentifier.Qualify(Table, OutboxSchema(probe))} (id integer NOT NULL);", ct);
        var bare = await FindAsync(probe, ct);
        Assert.True(bare.Exists);
        Assert.False(bare.IsComplete);
    }

    [Fact(DisplayName = "A view with the table's name is not the table")]
    public async Task A_view_is_not_the_table()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var probe = await Fixture.CreateHistoryProbeAsync(history: null);

        await ExecuteAsync(probe, $"CREATE VIEW {OutboxIdentifier.Qualify(Table, OutboxSchema(probe))} AS SELECT 1 AS id;", ct);
        var found = await FindAsync(probe, ct);
        Assert.False(found.Exists);
        Assert.False(found.IsComplete);
    }

    private Task<GetOutboxTableResponse> FindAsync(IMigrationHistoryProbe probe, CancellationToken ct) =>
        TestDdl.RunAsync(async () =>
        {
            await using var connection = await Fixture.OpenConnectionAsync(probe.ConnectionString, ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            var sql = ProviderSqlResources.Catalog(Fixture.DialectToken, OutboxSchema(probe), Table);
            return await new GetOutboxTableHandler(connection, sql, TimeoutSeconds).HandleAsync(new GetOutboxTableQuery(tx), ct);
        });

    /// <summary>The schema a producer's table is in: the probe's on a server, and on SQLite <c>main</c>, outside the ledger's prefix.</summary>
    private string OutboxSchema(IMigrationHistoryProbe probe) => Fixture.DialectToken == "sqlite" ? "main" : probe.SchemaName;

    private Task ExecuteAsync(IMigrationHistoryProbe probe, string ddl, CancellationToken ct) =>
        TestDdl.RunAsync(async () =>
        {
            await using var connection = await Fixture.OpenConnectionAsync(probe.ConnectionString, ct);
            await using var command = connection.CreateCommand();
            command.CommandText = ddl;
            await command.ExecuteNonQueryAsync(ct);
        });
}
