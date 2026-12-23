using System.Data.Common;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Acta.Verify;

/// <summary>A step's row; <c>ModifiedTicks</c> is its last state change in database ticks.</summary>
internal sealed record StepObservation(long JobId, string Name, int Status, string Result, long ModifiedTicks);

/// <summary>The settings a worker resolved after applying the harness's overrides to the product defaults.</summary>
internal sealed record WorkerSettings(
    int Executors,
    double HeartbeatSeconds,
    int LeaseSeconds,
    double SafetyPollMs,
    double DeadAfterSeconds
)
{
    public static WorkerSettings From(JobsOptions options) =>
        new(
            options.MaxConcurrentExecutors,
            options.Advanced.HeartbeatInterval.TotalSeconds,
            (int)options.Advanced.LeaseTtl.TotalSeconds,
            options.Advanced.SafetyPollInterval.TotalMilliseconds,
            options.Advanced.WorkerDeadAfter.TotalSeconds
        );
}

/// <summary>Per-table storage and tuple statistics captured at the end of a trial.</summary>
public sealed record TableFootprint(string TableName, long LiveBytes, long IndexBytes, long TotalBytes, long LiveTuples, long DeadTuples);

/// <summary>Database disk footprint and bloat telemetry captured at the end of a trial before schema teardown.</summary>
public sealed record StorageFootprint(
    string Provider,
    long LiveBytes,
    long AllocatedBytes,
    long? WalOrLogBytes,
    long DeadTuples,
    double? BloatRatio,
    IReadOnlyList<TableFootprint> Tables
)
{
    /// <summary>Formats storage and bloat measurements as trial metrics.</summary>
    public Dictionary<string, Metric> ToMetrics(long completedRoots)
    {
        var metrics = new Dictionary<string, Metric>(StringComparer.Ordinal)
        {
            ["database_live_storage"] = new(
                LiveBytes,
                "bytes",
                Reason: "Logical used table and index storage captured at trial end before schema drop."
            ),
            ["database_allocated_storage"] = new(
                AllocatedBytes,
                "bytes",
                Reason: "Allocated database storage (data + index + WAL/log files where applicable) at trial end."
            ),
            ["database_wal_or_log_bytes"] = WalOrLogBytes is { } walOrLog
                ? new(
                    walOrLog,
                    "bytes",
                    Reason: "WAL file size (SQLite), used transaction log bytes (SQL Server), or the server's running count of WAL bytes written (PostgreSQL), at trial end."
                )
                : Metric.Missing(
                    "bytes",
                    Provider == "mssql"
                        ? "The read of sys.dm_db_log_space_usage failed."
                        : "The read of pg_stat_wal failed: PostgreSQL before 14 has no such view, and a role can lack the right to read it."
                ),
            ["database_dead_tuples"] =
                Provider == "pg"
                    ? new(DeadTuples, "tuples", Reason: "Sum of pg_stat_user_tables.n_dead_tup across the trial schema.")
                    : Metric.Missing("tuples", $"Dead-tuple counter is PostgreSQL-specific (provider is {Provider})."),
            ["database_bloat_ratio"] = BloatRatio is { } bloat
                ? new(
                    bloat,
                    "ratio",
                    Reason: Provider switch
                    {
                        "sqlite" => "SQLite freelist_count / page_count at trial end.",
                        "pg" => "PostgreSQL n_dead_tup / (n_live_tup + n_dead_tup) across the trial schema.",
                        _ => "SQL Server (allocated_pages - used_pages) / allocated_pages across the trial schema.",
                    }
                )
                : Metric.Missing("ratio", "Zero pages or tuples recorded; bloat ratio undefined."),
            ["database_bytes_per_root"] =
                completedRoots > 0
                    ? new(LiveBytes / (double)completedRoots, "bytes/root", Reason: "Live schema bytes per completed root job.")
                    : Metric.Missing("bytes/root", "No completed roots."),
        };
        return metrics;
    }
}

/// <summary>Collects provider-native database footprint and bloat telemetry for a live trial database.</summary>
internal static class StorageFootprintCollector
{
    public static async Task<StorageFootprint?> CaptureAsync(OwnedProvider state, CancellationToken ct)
    {
        try
        {
            return state.Provider switch
            {
                "sqlite" => await CaptureSqliteAsync(state, ct),
                "pg" => await CapturePostgresAsync(state, ct),
                "mssql" => await CaptureSqlServerAsync(state, ct),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<StorageFootprint> CaptureSqliteAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        var pageSize = await ScalarInt64Async(connection, "PRAGMA page_size;", ct);
        var pageCount = await ScalarInt64Async(connection, "PRAGMA page_count;", ct);
        var freelistCount = await ScalarInt64Async(connection, "PRAGMA freelist_count;", ct);

        var dataSource = new SqliteConnectionStringBuilder(state.ConnectionString).DataSource;
        var dbBytes = FileBytes(dataSource);
        var walBytes = FileBytes(dataSource + "-wal");
        var shmBytes = FileBytes(dataSource + "-shm");

        var liveBytes = Math.Max(0L, pageCount - freelistCount) * pageSize;
        var allocatedBytes = Math.Max(pageCount * pageSize, dbBytes) + walBytes + shmBytes;
        double? bloat = pageCount > 0 ? freelistCount / (double)pageCount : 0.0;
        return new("sqlite", liveBytes, allocatedBytes, walBytes, 0, bloat, []);
    }

    private static async Task<StorageFootprint> CapturePostgresAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                s.relname,
                pg_relation_size(s.relid),
                pg_indexes_size(s.relid),
                pg_total_relation_size(s.relid),
                COALESCE(s.n_live_tup, 0),
                COALESCE(s.n_dead_tup, 0)
            FROM pg_stat_user_tables s
            WHERE s.schemaname = @schema
            ORDER BY pg_total_relation_size(s.relid) DESC, s.relname;
            """;
        var schemaParam = command.CreateParameter();
        schemaParam.ParameterName = "@schema";
        schemaParam.Value = state.LedgerSchema;
        command.Parameters.Add(schemaParam);

        List<TableFootprint> tables = [];
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                tables.Add(
                    new(
                        reader.GetString(0),
                        reader.GetInt64(1),
                        reader.GetInt64(2),
                        reader.GetInt64(3),
                        reader.GetInt64(4),
                        reader.GetInt64(5)
                    )
                );
            }
        }

        var dbSize = await ScalarInt64Async(connection, "SELECT pg_database_size(current_database());", ct);
        var walBytes = await ReadWalBytesAsync(connection, ct);

        var liveBytes = tables.Sum(t => t.TotalBytes);
        var liveTuples = tables.Sum(t => t.LiveTuples);
        var deadTuples = tables.Sum(t => t.DeadTuples);
        double? bloat = liveTuples + deadTuples > 0 ? deadTuples / (double)(liveTuples + deadTuples) : 0.0;
        return new("pg", liveBytes, Math.Max(liveBytes, dbSize), walBytes, deadTuples, bloat, tables);
    }

    /// <summary>PostgreSQL's running count of WAL bytes, or null when the read fails.</summary>
    internal static async Task<long?> ReadWalBytesAsync(DbConnection connection, CancellationToken ct)
    {
        try
        {
            return await ScalarInt64Async(connection, "SELECT wal_bytes FROM pg_stat_wal;", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<StorageFootprint> CaptureSqlServerAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var connection = await state.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
                t.name,
                CAST(SUM(CASE WHEN p.index_id IN (0, 1) THEN a.used_pages ELSE 0 END) AS BIGINT) * 8192,
                CAST(SUM(CASE WHEN p.index_id NOT IN (0, 1) THEN a.used_pages ELSE 0 END) AS BIGINT) * 8192,
                CAST(SUM(a.total_pages) AS BIGINT) * 8192,
                CAST(SUM(CASE WHEN p.index_id IN (0, 1) AND a.type = 1 THEN p.rows ELSE 0 END) AS BIGINT)
            FROM sys.tables t
            JOIN sys.partitions p ON p.object_id = t.object_id
            JOIN sys.allocation_units a ON a.container_id = p.partition_id
            WHERE SCHEMA_NAME(t.schema_id) = @schema
            GROUP BY t.name
            ORDER BY SUM(a.total_pages) DESC, t.name;
            """;
        var schemaParam = command.CreateParameter();
        schemaParam.ParameterName = "@schema";
        schemaParam.Value = state.LedgerSchema;
        command.Parameters.Add(schemaParam);

        List<TableFootprint> tables = [];
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                tables.Add(
                    new(
                        reader.GetString(0),
                        Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture),
                        Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture),
                        0
                    )
                );
            }
        }

        var logBytes = await ReadLogBytesAsync(connection, ct);

        var liveBytes = tables.Sum(t => t.LiveBytes + t.IndexBytes);
        var allocatedBytes = tables.Sum(t => t.TotalBytes);
        double? bloat = allocatedBytes > 0 ? Math.Max(0L, allocatedBytes - liveBytes) / (double)allocatedBytes : 0.0;
        return new("mssql", liveBytes, allocatedBytes, logBytes, 0, bloat, tables);
    }

    /// <summary>SQL Server's used transaction log bytes, or null when the read fails.</summary>
    internal static async Task<long?> ReadLogBytesAsync(DbConnection connection, CancellationToken ct)
    {
        try
        {
            return await ScalarInt64Async(connection, "SELECT CAST(used_log_space_in_bytes AS BIGINT) FROM sys.dm_db_log_space_usage;", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<long> ScalarInt64Async(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static long FileBytes(string path) => File.Exists(path) ? new FileInfo(path).Length : 0L;
}

/// <summary>Reads the database server's running count of the deadlocks it has detected.</summary>
internal static class DeadlockCounter
{
    /// <summary>The count so far, or null where Verify reads no such counter or the read fails.</summary>
    public static async Task<long?> ReadAsync(OwnedProvider state, CancellationToken ct)
    {
        var sql = state.Provider switch
        {
            "pg" => "SELECT deadlocks FROM pg_stat_database WHERE datname = current_database();",
            "mssql" =>
                "SELECT cntr_value FROM sys.dm_os_performance_counters WHERE counter_name = N'Number of Deadlocks/sec' AND instance_name = N'_Total';",
            _ => null,
        };
        if (sql is null)
        {
            return null;
        }
        try
        {
            await using var connection = await state.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync(ct) is { } value and not DBNull
                ? Convert.ToInt64(value, CultureInfo.InvariantCulture)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(DurableRow[]))]
[JsonSerializable(typeof(StorageFootprint))]
[JsonSerializable(typeof(TableFootprint[]))]
internal sealed partial class TrialJson : JsonSerializerContext;
