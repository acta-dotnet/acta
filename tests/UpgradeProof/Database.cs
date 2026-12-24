using System.Data.Common;
using System.Reflection;
using System.Xml.Linq;
using Acta;
using Acta.Postgres;
using Acta.Sqlite;
using Acta.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace UpgradeProof;

/// <summary>
/// The proof's own database, named for the folder of its effects: a file in that folder, or a database on the server that
/// the settings file names.
/// </summary>
public sealed class Database(DbProvider provider, string folder, string settings)
{
    private readonly string _name = Path.GetFileName(folder);

    public string Driver
    {
        get
        {
            var driver = (
                provider switch
                {
                    DbProvider.Postgres => typeof(NpgsqlConnection),
                    DbProvider.SqlServer => typeof(SqlConnection),
                    _ => typeof(SqliteConnection),
                }
            ).Assembly;
            return $"{driver.GetName().Name} {VersionOf(driver)}";
        }
    }

    public void Use(IActaBuilder j) =>
        _ = provider switch
        {
            DbProvider.Postgres => j.UsePostgres(ConnectionString(_name)),
            DbProvider.SqlServer => j.UseSqlServer(ConnectionString(_name)),
            _ => j.UseSqlite(ConnectionString(_name)),
        };

    /// <summary>
    /// Drops what an earlier run left and creates the database empty, as infrastructure does: on SQL Server that leaves
    /// READ_COMMITTED_SNAPSHOT off. A SQLite file comes with its first open, and run.ps1 clears the folder.
    /// </summary>
    public async Task RecreateAsync()
    {
        switch (provider)
        {
            case DbProvider.Postgres:
                await ReadAsync("postgres", $"""DROP DATABASE IF EXISTS "{_name}" WITH (FORCE)""");
                await ReadAsync("postgres", $"""CREATE DATABASE "{_name}" """);
                break;

            case DbProvider.SqlServer:
                await ReadAsync(
                    "master",
                    $"""
                    IF DB_ID(N'{_name}') IS NOT NULL
                    BEGIN
                        ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                        DROP DATABASE [{_name}];
                    END
                    CREATE DATABASE [{_name}];
                    """
                );
                break;
        }
    }

    public static string VersionOf(Assembly assembly) =>
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private async Task<string?> ReadAsync(string database, string sql)
    {
        await using DbConnection connection = provider switch
        {
            DbProvider.Postgres => new NpgsqlConnection(ConnectionString(database)),
            DbProvider.SqlServer => new SqlConnection(ConnectionString(database)),
            _ => new SqliteConnection(ConnectionString(database)),
        };
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() as string;
    }

    private string ConnectionString(string database) =>
        provider switch
        {
            DbProvider.Postgres => new NpgsqlConnectionStringBuilder(Server("ACTA_TEST_PG")) { Database = database }.ConnectionString,
            DbProvider.SqlServer => new SqlConnectionStringBuilder(Server("ACTA_TEST_MSSQL"))
            {
                InitialCatalog = database,
            }.ConnectionString,
            _ => $"Data Source={Path.Combine(folder, "ledger.db")}",
        };

    private string Server(string variable) => XDocument.Load(settings).Descendants(variable).Single().Value;
}
