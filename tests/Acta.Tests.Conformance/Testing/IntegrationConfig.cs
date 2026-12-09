namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Reads integration-test connection strings from the environment, names the server the PostgreSQL one reaches, and
/// exposes the shared schema name used by all conformance tests in this assembly.
/// </summary>
/// <remarks>
/// <c>ACTA_TEST_MSSQL</c> and <c>ACTA_TEST_PG</c> carry the SQL Server and Postgres connection
/// strings; the fixture targets the shared <see cref="TestSchemaName"/> schema inside each.
/// </remarks>
public static class IntegrationConfig
{
    /// <summary>
    /// Shared schema name used by every conformance test in this assembly. Underscore (not
    /// hyphen) so unquoted <c>{{schema}}.table</c> references in the migrations parse correctly on both
    /// providers.
    /// </summary>
    public const string TestSchemaName = "acta_test";

    private static PgServer? s_postgresServer;

    /// <summary>
    /// SQL Server connection string, or <c>null</c> if the env var is unset. With <see cref="SqlServerRcsiOff"/> its
    /// catalog gains an <c>-rcsioff</c> suffix, so a run without read-committed snapshot never touches the main test
    /// database.
    /// </summary>
    public static string? SqlServerConnectionString =>
        Environment.GetEnvironmentVariable("ACTA_TEST_MSSQL") is { } connectionString && SqlServerRcsiOff
            ? WithCatalogSuffix(connectionString, "-rcsioff")
            : Environment.GetEnvironmentVariable("ACTA_TEST_MSSQL");

    /// <summary>
    /// <c>ACTA_TEST_MSSQL_RCSI=off</c>: the SQL Server bootstrap turns read-committed snapshot off after provisioning,
    /// so the suite runs on locking reads, as a database whose owner left the option off does.
    /// </summary>
    public static bool SqlServerRcsiOff =>
        string.Equals(Environment.GetEnvironmentVariable("ACTA_TEST_MSSQL_RCSI"), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>ACTA_TEST_MSSQL_IDS=countdown</c>: every schema the SQL Server fixture installs hands out <c>jobs</c> ids counting
    /// down. <c>tests/Acta.countdown.runsettings</c> sets it with a catalog of its own.
    /// </summary>
    public static bool SqlServerIdsCountDown =>
        string.Equals(Environment.GetEnvironmentVariable("ACTA_TEST_MSSQL_IDS"), "countdown", StringComparison.OrdinalIgnoreCase);

    private static string WithCatalogSuffix(string connectionString, string suffix)
    {
        // Both aliases take the suffix: SqlClient honours whichever comes last, so either may name the catalog.
        var builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connectionString };
        foreach (var key in new[] { "Initial Catalog", "Database" })
        {
            if (builder.TryGetValue(key, out var catalog))
            {
                builder[key] = $"{catalog}{suffix}";
            }
        }

        return builder.ConnectionString;
    }

    /// <summary>
    /// PostgreSQL connection string, or <c>null</c> if neither env var is set.
    /// </summary>
    public static string? PostgresConnectionString => Environment.GetEnvironmentVariable("ACTA_TEST_PG");

    /// <summary>
    /// The server <see cref="PostgresConnectionString"/> names. The PostgreSQL bootstrap reads it before any spec builds a
    /// host, so a spec, a probe, or the fixture asks here.
    /// </summary>
    internal static PgServer PostgresServer =>
        s_postgresServer ?? throw new InvalidOperationException("No connection has read the PostgreSQL server yet.");

    /// <summary>Reads the server from <c>version()</c> on the run's first call, and answers every later call from that read.</summary>
    internal static async ValueTask<PgServer> ReadPostgresServerAsync(System.Data.Common.DbConnection connection)
    {
        if (s_postgresServer is null)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT version()";
            var version = Convert.ToString(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            s_postgresServer =
                version.StartsWith("CockroachDB", StringComparison.Ordinal) ? PgServer.CockroachDb
                : version.Contains("-YB-", StringComparison.Ordinal) ? PgServer.YugabyteDb
                : PgServer.PostgreSql;
        }

        return s_postgresServer.Value;
    }

    /// <summary>
    /// Locate the repo root by walking upward from the test binary until <c>Acta.slnx</c> is
    /// found. Used to resolve the per-provider migration scripts.
    /// </summary>
    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Acta.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new InvalidOperationException($"Could not locate Acta.slnx walking up from {AppContext.BaseDirectory}.");
    }
}
