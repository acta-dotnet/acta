using System.Globalization;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;

namespace Acta.Tests.Conformance.SqlServer.Testing;

/// <summary>
/// SQL Server side of <see cref="IConformanceFixture"/>. Stateless dispatcher into
/// <see cref="SqlServerIntegrationSchema"/>, catalog queries, and the public
/// test read factories.
/// </summary>
public sealed partial class SqlServerConformanceFixture : IConformanceFixture
{
    /// <summary>
    /// Runs a catalog read or a probe's drop behind the test DDL gate: a plain SELECT against <c>sys.*</c> deadlocks with
    /// the DDL other specs run in parallel (<see cref="TestDdl"/>).
    /// </summary>
    private static async ValueTask<T> ReadCatalogAsync<T>(Func<ValueTask<T>> read) => await TestDdl.RunAsync(async () => await read());

    /// <summary>A routine changed under a concurrent bootstrap, or a timeout; never a deadlock, which the census counts instead.</summary>
    public bool IsTransient(System.Data.Common.DbException exception) => exception is SqlException { Number: 2801 or -2 };

    /// <summary>
    /// The instance's deadlocks since it started, from its performance counter: server-wide, so one suite per instance. Read
    /// through <c>master</c>, since the run starts before the test database exists. The read also starts
    /// <see cref="DeadlockSession"/>, so every deadlock from here on keeps its graph for <see cref="ReadDeadlocksAsync"/>.
    /// </summary>
    public async ValueTask<long?> ReadDeadlockCountAsync()
    {
        await using var conn = new SqlConnection(new SqlConnectionStringBuilder(Conn) { InitialCatalog = "master" }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        // system_health keeps graphs too, but writes them out only every couple of minutes; this session hands each over
        // within a second, in memory.
        cmd.CommandText =
            $"IF NOT EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = N'{DeadlockSession}') "
            + $"CREATE EVENT SESSION {DeadlockSession} ON SERVER ADD EVENT sqlserver.xml_deadlock_report "
            + "ADD TARGET package0.ring_buffer WITH (MAX_DISPATCH_LATENCY = 1 SECONDS); "
            + $"IF NOT EXISTS (SELECT 1 FROM sys.dm_xe_sessions WHERE name = N'{DeadlockSession}') "
            + $"ALTER EVENT SESSION {DeadlockSession} ON SERVER STATE = START; "
            + "SELECT cntr_value FROM sys.dm_os_performance_counters "
            + "WHERE counter_name LIKE N'Number of Deadlocks/sec%' AND instance_name = N'_Total'";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    /// <summary>The Extended Events session that keeps each deadlock's graph for the census.</summary>
    private const string DeadlockSession = "acta_test_deadlocks";

    /// <summary>
    /// The deadlock graphs <see cref="DeadlockSession"/> recorded since <paramref name="sinceUtc"/>, each reduced to one line
    /// per process (its statement, the lock it waited for, its isolation level) and one per resource (who held and who
    /// waited, in which mode).
    /// </summary>
    public async ValueTask<IReadOnlyList<string>> ReadDeadlocksAsync(DateTime sinceUtc)
    {
        // The session hands its events over within a second.
        await Task.Delay(TimeSpan.FromSeconds(2));
        await using var conn = new SqlConnection(new SqlConnectionStringBuilder(Conn) { InitialCatalog = "master" }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT CAST(t.target_data AS nvarchar(max)) FROM sys.dm_xe_session_targets t "
            + "JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address "
            + $"WHERE s.name = N'{DeadlockSession}' AND t.target_name = N'ring_buffer'";
        List<string> graphs = [];
        var buffer = await cmd.ExecuteScalarAsync() as string;
        foreach (var report in buffer is null ? [] : System.Xml.Linq.XElement.Parse(buffer).Elements("event"))
        {
            var at = DateTime.Parse(
                (string?)report.Attribute("timestamp") ?? "",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal
            );
            if (at >= sinceUtc && report.Descendants("deadlock").FirstOrDefault() is { } deadlock)
            {
                graphs.Add(DeadlockSummary(at, deadlock));
            }
        }
        return graphs;
    }

    private static string DeadlockSummary(DateTime at, System.Xml.Linq.XElement deadlock)
    {
        static string Squash(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        static string Short(string? text) => Squash(text) is { Length: > 240 } s ? s[..240] + "..." : Squash(text);
        var lines = new List<string>
        {
            $"deadlock at {at:HH:mm:ss.fff}Z, victim {(string?)deadlock.Element("victim-list")?.Element("victimProcess")?.Attribute("id")}",
        };
        foreach (var process in deadlock.Descendants("process"))
        {
            // system_health often keeps "unknown" as a frame's text; the input buffer then carries the statement.
            var frame = process.Descendants("frame").FirstOrDefault(f => Squash(f.Value) is { Length: > 0 } and not "unknown");
            lines.Add(
                $"  process {(string?)process.Attribute("id")} ({(string?)process.Attribute("isolationlevel")}) waits {(string?)process.Attribute("lockMode")} on {(string?)process.Attribute("waitresource")}: "
                    + (
                        frame is null
                            ? Short(process.Element("inputbuf")?.Value)
                            : $"{(string?)frame.Attribute("procname")} {Short(frame.Value)}"
                    )
            );
        }
        foreach (var resource in deadlock.Element("resource-list")?.Elements() ?? [])
        {
            var owners = string.Join(
                ", ",
                resource.Descendants("owner").Select(o => $"{(string?)o.Attribute("id")} {(string?)o.Attribute("mode")}")
            );
            var waiters = string.Join(
                ", ",
                resource.Descendants("waiter").Select(w => $"{(string?)w.Attribute("id")} {(string?)w.Attribute("mode")}")
            );
            lines.Add(
                $"  {resource.Name.LocalName} {(string?)resource.Attribute("objectname") ?? (string?)resource.Attribute("resource_description")} {(string?)resource.Attribute("indexname")}: held by {owners}; wanted by {waiters}"
            );
        }
        return string.Join('\n', lines);
    }

    /// <summary>
    /// The user tables in <paramref name="schemaName"/> via the SQL Server information_schema.
    /// </summary>
    public ValueTask<IReadOnlyList<string>> ListTablesAsync(string schemaName) => ReadCatalogAsync(() => ListTablesCoreAsync(schemaName));

    private async ValueTask<IReadOnlyList<string>> ListTablesCoreAsync(string schemaName)
    {
        var conn = IntegrationConfig.SqlServerConnectionString!;
        var builder = new SqlConnectionStringBuilder(conn) { TrustServerCertificate = true };

        await using var c = new SqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            "SELECT table_name FROM information_schema.tables WHERE table_schema = @s AND table_type = 'BASE TABLE' ORDER BY table_name;";
        cmd.Parameters.Add(new SqlParameter("@s", schemaName));
        var names = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            names.Add(r.GetString(0));
        }

        return names;
    }

    public ValueTask<IReadOnlyList<(string Name, bool Nullable, int? MaxLength)>> ListColumnsAsync(string schemaName, string tableName) =>
        ReadCatalogAsync(() => ListColumnsCoreAsync(schemaName, tableName));

    private async ValueTask<IReadOnlyList<(string Name, bool Nullable, int? MaxLength)>> ListColumnsCoreAsync(
        string schemaName,
        string tableName
    )
    {
        var builder = new SqlConnectionStringBuilder(IntegrationConfig.SqlServerConnectionString!) { TrustServerCertificate = true };
        await using var c = new SqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText =
            "SELECT column_name, is_nullable, character_maximum_length FROM information_schema.columns WHERE table_schema = @s AND table_name = @t ORDER BY column_name;";
        cmd.Parameters.Add(new SqlParameter("@s", schemaName));
        cmd.Parameters.Add(new SqlParameter("@t", tableName));
        var cols = new List<(string, bool, int?)>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            cols.Add((r.GetString(0), r.GetString(1) == "YES", r.IsDBNull(2) ? null : r.GetInt32(2)));
        }

        return cols;
    }

    public ValueTask<IReadOnlyList<DbIndexInfo>> ListIndexesAsync(string schemaName, string tableName) =>
        ReadCatalogAsync(() => ListIndexesCoreAsync(schemaName, tableName));

    private async ValueTask<IReadOnlyList<DbIndexInfo>> ListIndexesCoreAsync(string schemaName, string tableName)
    {
        var builder = new SqlConnectionStringBuilder(IntegrationConfig.SqlServerConnectionString!) { TrustServerCertificate = true };
        await using var c = new SqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT i.name AS index_name, i.is_unique, c.name AS column_name, ic.key_ordinal
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            JOIN sys.tables t ON t.object_id = i.object_id
            WHERE SCHEMA_NAME(t.schema_id) = @s AND t.name = @t AND i.type > 0 AND ic.key_ordinal > 0
            ORDER BY i.name, ic.key_ordinal;
            """;
        cmd.Parameters.Add(new SqlParameter("@s", schemaName));
        cmd.Parameters.Add(new SqlParameter("@t", tableName));
        var dict = new Dictionary<string, (bool IsUnique, List<string> Columns)>(StringComparer.Ordinal);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var name = r.GetString(0);
            var isUnique = r.GetBoolean(1);
            var col = r.GetString(2);
            if (!dict.TryGetValue(name, out var entry))
            {
                dict[name] = entry = (isUnique, []);
            }
            entry.Columns.Add(col);
        }
        return dict.Select(kv => new DbIndexInfo(kv.Key, kv.Value.IsUnique, kv.Value.Columns)).ToList();
    }

    public ValueTask<IReadOnlyList<DbForeignKeyInfo>> ListForeignKeysAsync(string schemaName, string tableName) =>
        ReadCatalogAsync(() => ListForeignKeysCoreAsync(schemaName, tableName));

    private async ValueTask<IReadOnlyList<DbForeignKeyInfo>> ListForeignKeysCoreAsync(string schemaName, string tableName)
    {
        var builder = new SqlConnectionStringBuilder(IntegrationConfig.SqlServerConnectionString!) { TrustServerCertificate = true };
        await using var c = new SqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT pc.name AS column_name, rt.name AS target_table, rc.name AS target_column, fk.delete_referential_action_desc AS on_delete
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.tables pt ON pt.object_id = fk.parent_object_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE SCHEMA_NAME(pt.schema_id) = @s AND pt.name = @t
            ORDER BY fk.name, fkc.constraint_column_id;
            """;
        cmd.Parameters.Add(new SqlParameter("@s", schemaName));
        cmd.Parameters.Add(new SqlParameter("@t", tableName));
        var fks = new List<DbForeignKeyInfo>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var onDelete = r.GetString(3) switch
            {
                "CASCADE" => "cascade",
                "SET_NULL" => "set_null",
                _ => "no_action",
            };
            fks.Add(new DbForeignKeyInfo(r.GetString(0), r.GetString(1), r.GetString(2), onDelete));
        }
        return fks;
    }

    public ValueTask<IReadOnlyList<DbCheckInfo>> ListCheckConstraintsAsync(string schemaName, string tableName) =>
        ReadCatalogAsync(() => ListCheckConstraintsCoreAsync(schemaName, tableName));

    private async ValueTask<IReadOnlyList<DbCheckInfo>> ListCheckConstraintsCoreAsync(string schemaName, string tableName)
    {
        var builder = new SqlConnectionStringBuilder(IntegrationConfig.SqlServerConnectionString!) { TrustServerCertificate = true };
        await using var c = new SqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT cc.name AS check_name
            FROM sys.check_constraints cc
            JOIN sys.tables t ON t.object_id = cc.parent_object_id
            WHERE SCHEMA_NAME(t.schema_id) = @s AND t.name = @t AND cc.name LIKE 'ck[_]%'
            ORDER BY cc.name;
            """;
        cmd.Parameters.Add(new SqlParameter("@s", schemaName));
        cmd.Parameters.Add(new SqlParameter("@t", tableName));
        var checks = new List<DbCheckInfo>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            checks.Add(new DbCheckInfo(r.GetString(0)));
        }
        return checks;
    }

    public ValueTask<IReadOnlyList<(string Column, string Collation)>> ListCollationOverridesAsync(string schemaName, string tableName) =>
        ReadCatalogAsync(() => ListCollationOverridesCoreAsync(schemaName, tableName));

    private async ValueTask<IReadOnlyList<(string Column, string Collation)>> ListCollationOverridesCoreAsync(
        string schemaName,
        string tableName
    )
    {
        var builder = new SqlConnectionStringBuilder(IntegrationConfig.SqlServerConnectionString!) { TrustServerCertificate = true };
        await using var c = new SqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT c.name, c.collation_name
            FROM sys.columns c
            JOIN sys.tables t ON t.object_id = c.object_id
            JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = @s AND t.name = @t
              AND c.collation_name IS NOT NULL
              AND c.collation_name <> CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation'))
            ORDER BY c.name;
            """;
        cmd.Parameters.Add(new SqlParameter("@s", schemaName));
        cmd.Parameters.Add(new SqlParameter("@t", tableName));
        var overrides = new List<(string, string)>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            overrides.Add((r.GetString(0), r.GetString(1)));
        }

        return overrides;
    }

    public ValueTask<IIntegrationSchema> CreateSchemaAsync() => SqlServerIntegrationSchema.CreateAsync();

    public ValueTask<int> CountTablesAsync(string schemaName) => ReadCatalogAsync(() => CountTablesCoreAsync(schemaName));

    private async ValueTask<int> CountTablesCoreAsync(string schemaName)
    {
        var conn = IntegrationConfig.SqlServerConnectionString!;
        var builder = new SqlConnectionStringBuilder(conn) { TrustServerCertificate = true };

        await using var c = new SqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE SCHEMA_NAME(schema_id) = @s;";
        cmd.Parameters.Add(new SqlParameter("@s", schemaName));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    public void ApplyPeer(IActaBuilder builder, string name, string schemaName) =>
        builder.AddLedger(name, l => l.UseSqlServer(HostConnectionString(), schemaName));

    private static string HostConnectionString()
    {
        var connString = IntegrationConfig.SqlServerConnectionString
            ?? throw new InvalidOperationException("SQL Server tests require ACTA_TEST_MSSQL.");
        // A host's wait for a pooled connection is guarded as the bootstrap's is (SqlServerIntegrationSchema says why).
        var sb = new SqlConnectionStringBuilder(connString)
        {
            TrustServerCertificate = true,
            ConnectTimeout = (int)SpecWaits.Gate.TotalSeconds,
        };
        if (string.IsNullOrWhiteSpace(sb.InitialCatalog))
        {
            throw new InvalidOperationException(
                "SQL Server test connection string must specify an Initial Catalog (target database). "
                    + "Otherwise the runtime registration store would connect to `master` and fail with "
                    + "`Invalid object name <schema>.namespaces`."
            );
        }

        return sb.ConnectionString;
    }

    public void ApplyProvider(IActaBuilder builder, string schemaName)
    {
        var connectionString = HostConnectionString();

        // A test never retries a deadlock: the census fails the run on any, and the lock order is fixed instead. A
        // statement waits behind the suite's first wave as an open does, so the same gate bounds it.
        builder.UseSqlServer(opts =>
        {
            opts.ConnectionString = connectionString;
            opts.Schema = schemaName;
            opts.Advanced.DeadlockRetryAttempts = 1;
            opts.Advanced.CommandTimeout = SpecWaits.Gate;
        });
    }

    // SQL Server has no CREATE TABLE IF NOT EXISTS; guard with an OBJECT_ID existence check.
    public async ValueTask<string> EnsureBusinessProbeTableAsync(
        System.Data.Common.DbConnection connection,
        string schemaName,
        string tableName
    )
    {
        var qualified = $"{schemaName}.{tableName}";
        await TestDdl.RunAsync(async () =>
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"IF OBJECT_ID('{qualified}', 'U') IS NULL CREATE TABLE {qualified} (marker varchar(128) NOT NULL);";
            await cmd.ExecuteNonQueryAsync();
        });
        return qualified;
    }
}
