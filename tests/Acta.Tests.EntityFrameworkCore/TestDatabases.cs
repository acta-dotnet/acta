using System.Globalization;
using Microsoft.Data.SqlClient;
using Npgsql;
using Xunit;

[assembly: AssemblyFixture(typeof(Acta.Tests.EntityFrameworkCore.TestDatabases))]

namespace Acta.Tests.EntityFrameworkCore;

public enum Provider
{
    Postgres,
    SqlServer,
    Sqlite,
}

/// <summary>
/// One shop database per provider, made ready once for the run, so a spec pays only for its own statements. On each
/// server it is this project's own database, <c>acta-test-ef</c>, created when missing and kept between runs; on SQLite a
/// temp file the run deletes. A server the settings do not name is skipped.
/// </summary>
public sealed class TestDatabases : IAsyncLifetime
{
    public const string Name = "acta-test-ef";

    private readonly Dictionary<Provider, ShopDatabase> _ready = [];

    public async ValueTask InitializeAsync()
    {
        // The run's own namespace: every spec of the run shares it and finds its rows by keys of its own.
        var run = "ef-" + Random.Shared.NextInt64(1L << 48).ToString("x12", CultureInfo.InvariantCulture);
        var folder = Path.Combine(Path.GetTempPath(), Name);
        Directory.CreateDirectory(folder);
        List<(Provider Provider, string ConnectionString)> wanted = [(Provider.Sqlite, $"Data Source={Path.Combine(folder, run + ".db")}")];
        if (Environment.GetEnvironmentVariable("ACTA_TEST_PG") is { Length: > 0 } pg)
        {
            wanted.Add((Provider.Postgres, new NpgsqlConnectionStringBuilder(pg) { Database = Name }.ConnectionString));
        }
        if (Environment.GetEnvironmentVariable("ACTA_TEST_MSSQL") is { Length: > 0 } mssql)
        {
            wanted.Add((Provider.SqlServer, new SqlConnectionStringBuilder(mssql) { InitialCatalog = Name }.ConnectionString));
        }
        foreach (var database in await Task.WhenAll(wanted.Select(w => ShopDatabase.StartAsync(w.Provider, w.ConnectionString, run))))
        {
            _ready[database.Provider] = database;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var database in _ready.Values)
        {
            await database.DisposeAsync();
        }
    }

    /// <summary>The provider's database, or a skip that names the variable when the settings give none.</summary>
    public ShopDatabase For(Provider provider)
    {
        if (!_ready.TryGetValue(provider, out var database))
        {
            Assert.Skip(
                $"{provider} needs {(provider == Provider.Postgres ? "ACTA_TEST_PG" : "ACTA_TEST_MSSQL")}: run with --settings tests/Acta.runsettings."
            );
        }
        return database;
    }
}
