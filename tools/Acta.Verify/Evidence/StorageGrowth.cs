using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Acta.Verify;

/// <summary>
/// One read of the storage figure a database is judged by. PostgreSQL's reading also holds the live rows its dead rows are
/// a share of, and the server's count of WAL bytes written.
/// </summary>
internal sealed record StorageReading(long Value, long? LiveRows = null, long? WalBytes = null);

/// <summary>What a trial's two readings say against its scenario's limit, in a sentence and as metrics.</summary>
internal sealed record StorageVerdict(bool Passed, string Detail, IReadOnlyDictionary<string, Metric> Metrics);

/// <summary>
/// Judges how much of a database's storage a trial left unusable: dead rows on PostgreSQL, used transaction log on SQL
/// Server, the write-ahead log file on SQLite. Total size is no such figure, since it grows with every job retention keeps.
/// </summary>
internal static class StorageGrowth
{
    /// <summary>The figure's name on <paramref name="provider"/>, and where it is read.</summary>
    public static (string Name, string Source) Figure(string provider) =>
        provider switch
        {
            "pg" => ("dead rows", "pg_stat_user_tables"),
            "mssql" => ("used log", "sys.dm_db_log_space_usage"),
            "sqlite" => ("-wal file", "the file beside the database"),
            _ => ("storage", $"Verify judges none on {provider}"),
        };

    /// <summary>The figure now, or null when it could not be read or the answer was empty.</summary>
    public static async Task<StorageReading?> ReadAsync(OwnedProvider state, CancellationToken ct)
    {
        try
        {
            if (state.Provider == "sqlite")
            {
                var database = new SqliteConnectionStringBuilder(state.ConnectionString).DataSource;
                return File.Exists(database) && StorageFootprintCollector.FileBytes(database + "-wal") is { } wal ? new(wal) : null;
            }
            await using var connection = await state.OpenAsync(ct);
            return state.Provider switch
            {
                "pg" => await ReadDeadRowsAsync(connection, state.LedgerSchema, ct),
                "mssql" => await StorageFootprintCollector.ReadLogBytesAsync(connection, ct) is { } log ? new(log) : null,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The dead and live rows PostgreSQL counts in <paramref name="schema"/>, or null when it lists no table there.</summary>
    internal static async Task<StorageReading?> ReadDeadRowsAsync(DbConnection connection, string schema, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CAST(SUM(n_dead_tup) AS bigint), CAST(SUM(n_live_tup) AS bigint)
            FROM pg_stat_user_tables
            WHERE schemaname = @schema;
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@schema";
        parameter.Value = schema;
        command.Parameters.Add(parameter);
        long dead;
        long live;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                return null;
            }
            (dead, live) = (reader.GetInt64(0), reader.GetInt64(1));
        }
        return new(dead, live, await StorageFootprintCollector.ReadWalBytesAsync(connection, ct));
    }

    /// <summary>
    /// The verdict on the growth from <paramref name="start"/> to <paramref name="end"/>; null is a figure that could not be
    /// read, which never passes. A fall passes: a vacuum lowers the dead rows, and a truncation lowers the used log.
    /// </summary>
    public static StorageVerdict Judge(string provider, StorageReading? start, StorageReading? end, long completedJobs, double limit)
    {
        var (name, source) = Figure(provider);
        var (countUnit, growthUnit) = provider == "pg" ? ("rows", "ratio") : ("bytes", "bytes");
        // Dead rows are subtracted as rows and only then taken as a share: the share of the few rows a fresh schema holds is noise.
        var growth = provider == "pg" ? (end?.Value - start?.Value) / (double?)(end?.Value + end?.LiveRows) : end?.Value - start?.Value;
        string? unread =
            start is null || end is null
                ? $"the {name} could not be read {(start is null ? "before the first arrival" : "at the drain's end")} ({source})"
            : provider == "pg" && !(end.LiveRows >= Math.Max(1, completedJobs))
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"PostgreSQL counts {end.LiveRows:N0} live rows after {completedJobs:N0} completed jobs, so its statistics were reset or never filled ({source})"
                )
            : null;
        var passed = unread is null && growth <= limit;
        var limitMetric = new Metric(limit, growthUnit, Reason: "The scenario's storage_limit.");
        var growthMetric = unread is null ? new Metric(growth, growthUnit) : Metric.Missing(growthUnit, unread);
        Dictionary<string, Metric> metrics = new(StringComparer.Ordinal)
        {
            ["storage_start"] = Reading(start),
            ["storage_end"] = Reading(end),
            ["storage_growth"] = growthMetric,
            ["storage_limit"] = limitMetric,
        };
        if (provider == "pg")
        {
            // The count covers the whole server and starts again when its statistics are reset.
            metrics["database_wal_bytes_per_root"] =
                end?.WalBytes - start?.WalBytes is >= 0 and var written && completedJobs > 0
                    ? new(
                        written / (double)completedJobs,
                        "bytes/root",
                        Reason: "WAL the server wrote per completed job; reported, not judged."
                    )
                    : Metric.Missing("bytes/root", "pg_stat_wal could not be read at both ends, or its count was reset between them.");
        }
        return new(
            passed,
            unread is not null
                ? $"Storage could not be judged: {unread}."
                : $"Storage is {(passed ? "within" : "over")} its limit: the {name} went from {Text(metrics["storage_start"])} to {Text(metrics["storage_end"])}, a growth of {Text(growthMetric)}; the limit is {Text(limitMetric)}.",
            metrics
        );

        Metric Reading(StorageReading? reading) =>
            reading is null ? Metric.Missing(countUnit, $"The read failed or answered nothing ({source}).") : new(reading.Value, countUnit);
    }

    /// <summary>A storage metric in words: a plain count, megabytes, or a share of all rows.</summary>
    public static string Text(Metric metric) =>
        metric switch
        {
            { Value: null } => "not read",
            { Unit: "ratio" } => $"{metric.Value.Value.ToString("0.##%", CultureInfo.InvariantCulture)} of all rows",
            { Unit: "bytes" } => $"{(metric.Value.Value / 1048576).ToString("N1", CultureInfo.InvariantCulture)} MB",
            _ => metric.Value.Value.ToString("N0", CultureInfo.InvariantCulture),
        };
}
