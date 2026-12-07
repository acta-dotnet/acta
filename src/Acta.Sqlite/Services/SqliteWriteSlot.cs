using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Acta.Sqlite;

/// <summary>
/// Process-static serialized write slot for one SQLite database identity and normalized writer option set: shares
/// one write queue per database identity while keeping each distinct connection-string option set (e.g.
/// <c>Mode=ReadOnly</c> vs <c>Mode=ReadWriteCreate</c>) on its own non-pooled persistent writer connection with
/// <c>acta_error</c> registered once off-pool. Closing all active sessions or removing the database closes every
/// handle immediately so Windows can delete the database file and ephemeral databases release their memory.
/// </summary>
internal sealed class SqliteWriteSlot
{
    private const int MaxPreparedCommands = 256;
    private static bool IsCaseInsensitiveFileSystem => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    private static readonly ConcurrentDictionary<string, DatabaseEntry> Entries = new(StringComparer.Ordinal);

    private readonly string _writerConnectionString;
    private readonly SqliteDialect _dialect;
    private readonly Lock _lifecycleGate = new();
    private readonly SemaphoreSlim _internalWriteGate = new(1, 1);
    private readonly SqliteCommand _stagingCommand = new();
    private readonly Dictionary<string, SqliteCommand> _preparedCommands = new(StringComparer.Ordinal);

    private SqliteConnection? _writer;
    private int _activeSessions;

    private SqliteWriteSlot(string writerConnectionString, SqliteDialect dialect)
    {
        _writerConnectionString = writerConnectionString;
        _dialect = dialect;
    }

    internal static SemaphoreSlim GetQueue(string connectionString) =>
        Entries.GetOrAdd(DatabaseIdentity(connectionString), static _ => new DatabaseEntry()).Queue;

    internal static IOwnedWriteSession AcquireSession(string connectionString, SqliteDialect dialect)
    {
        var entry = Entries.GetOrAdd(DatabaseIdentity(connectionString), static _ => new DatabaseEntry());
        var (slotKey, writerConnectionString) = NormalizeWriterOptions(connectionString, IsCaseInsensitiveFileSystem);
        var slot = entry.GetOrAddSlot(slotKey, writerConnectionString, dialect);
        lock (slot._lifecycleGate)
        {
            slot._activeSessions++;
        }
        return new SessionLease(slot);
    }

    internal static void Remove(string connectionString)
    {
        if (Entries.TryRemove(DatabaseIdentity(connectionString), out var entry))
        {
            entry.CloseAll();
        }
    }

    /// <summary>Number of prepared statements currently cached on the active write slot(s) for <paramref name="connectionString"/>.</summary>
    internal static int PreparedCommandCount(string connectionString) =>
        Entries.TryGetValue(DatabaseIdentity(connectionString), out var entry) ? entry.PreparedCommandCount() : 0;

    /// <summary>
    /// A plain file database is its resolved full path however the connection string spells it (case-folded on Windows
    /// and macOS, where default filesystems are case-insensitive); URI, in-memory, and <c>memdb</c> names stay
    /// case-sensitive on every OS.
    /// </summary>
    internal static string DatabaseIdentity(string connectionString) => DatabaseIdentityFor(connectionString, IsCaseInsensitiveFileSystem);

    internal static string DatabaseIdentityFor(string connectionString, bool caseInsensitiveFileSystem)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (!IsPlainFileNotMemDb(builder))
        {
            return connectionString;
        }

        var fullPath = ResolveDatabaseFilePath(builder.DataSource);
        return caseInsensitiveFileSystem ? fullPath.ToUpperInvariant() : fullPath;
    }

    /// <summary>
    /// Keeps the caller's exact <c>Data Source</c> on <c>WriterConnectionString</c> (only disabling pooling) so
    /// <c>Microsoft.Data.Sqlite</c> expands <c>|DataDirectory|</c> and <c>AppDomain.CurrentDomain.GetData("DataDirectory")</c>
    /// identically for writer, readers, and migrator, while deriving <c>SlotKey</c> from the resolved path.
    /// </summary>
    internal static (string SlotKey, string WriterConnectionString) NormalizeWriterOptions(
        string connectionString,
        bool caseInsensitiveFileSystem
    )
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var fullPath = IsPlainFileNotMemDb(builder) ? ResolveDatabaseFilePath(builder.DataSource) : null;

        builder.Pooling = false;
        var writerConnectionString = builder.ConnectionString;

        string slotKey;
        if (fullPath is not null)
        {
            builder.DataSource = caseInsensitiveFileSystem ? fullPath.ToUpperInvariant() : fullPath;
            slotKey = builder.ConnectionString;
        }
        else
        {
            slotKey = writerConnectionString;
        }

        return (slotKey, writerConnectionString);
    }

    private static string ResolveDatabaseFilePath(string dataSource)
    {
        const string dataDirectoryMacro = "|DataDirectory|";
        var dataDirectory = AppDomain.CurrentDomain.GetData("DataDirectory") as string;

        if (dataSource.StartsWith(dataDirectoryMacro, StringComparison.OrdinalIgnoreCase))
        {
            var tail = dataSource[dataDirectoryMacro.Length..];
            if (!string.IsNullOrEmpty(dataDirectory))
            {
                return Path.GetFullPath(Path.Combine(dataDirectory, tail));
            }

            return dataSource;
        }

        if (!Path.IsPathRooted(dataSource) && !string.IsNullOrEmpty(dataDirectory))
        {
            return Path.GetFullPath(Path.Combine(dataDirectory, dataSource));
        }

        return Path.GetFullPath(dataSource);
    }

    private static bool IsPlainFileNotMemDb(SqliteConnectionStringBuilder builder) =>
        SqliteSchemaMigrator.IsPlainFileSource(builder) && !string.Equals(builder.Vfs, "memdb", StringComparison.OrdinalIgnoreCase);

    private sealed class DatabaseEntry
    {
        private readonly ConcurrentDictionary<string, SqliteWriteSlot> _slots = new(StringComparer.Ordinal);

        public SemaphoreSlim Queue { get; } = new(1, 1);

        public SqliteWriteSlot GetOrAddSlot(string slotKey, string writerConnectionString, SqliteDialect dialect) =>
            _slots.GetOrAdd(
                slotKey,
                static (_, state) => new SqliteWriteSlot(state.writerConnectionString, state.dialect),
                (writerConnectionString, dialect)
            );

        public int PreparedCommandCount()
        {
            var total = 0;
            foreach (var slot in _slots.Values)
            {
                slot._internalWriteGate.Wait();
                try
                {
                    total += slot._preparedCommands.Count;
                }
                finally
                {
                    slot._internalWriteGate.Release();
                }
            }
            return total;
        }

        public void CloseAll()
        {
            foreach (var slot in _slots.Values)
            {
                slot.CloseConnections();
            }
        }
    }

    private void ThrowIfNoActiveSessions()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_activeSessions == 0, this);
        }
    }

    private async ValueTask<DbConnection> OpenWriterAsync(CancellationToken ct)
    {
        ThrowIfNoActiveSessions();

        if (_writer is { State: ConnectionState.Open } existing)
        {
            if (EnsureAutocommit(existing))
            {
                return existing;
            }

            ResetWriter();
        }
        else if (_writer is not null)
        {
            ResetWriter();
        }

        var connection = new SqliteConnection(_writerConnectionString);
        try
        {
            await connection.OpenAsync(ct);
            SqliteDialect.InstallErrorFunction(connection);
            SqliteDialect.ApplyConnectionPragmas(connection);
            SqliteDialect.MarkCallerPrepared(connection);
            ThrowIfNoActiveSessions();
            _writer = connection;
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private SqliteCommand PrepareWriteCommand(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        int timeoutSeconds,
        Action<DbCommand> bind,
        out bool cached
    )
    {
        var sqlite = (SqliteConnection)connection;
        _stagingCommand.CommandText = sql;
        _stagingCommand.Parameters.Clear();
        bind(_stagingCommand);
        _dialect.PrepareInlineCommand(_stagingCommand);
        var finalSql = _stagingCommand.CommandText;

        try
        {
            // Cold scripts that create temp tables cannot be pre-prepared before the temp table exists.
            var cacheable = ReferenceEquals(sqlite, _writer) && !ContainsTempTableDdl(finalSql);

            if (cacheable && _preparedCommands.TryGetValue(finalSql, out var existing))
            {
                CopyParameters(_stagingCommand.Parameters, existing.Parameters);
                existing.Transaction = (SqliteTransaction?)transaction;
                existing.CommandTimeout = timeoutSeconds;
                cached = true;
                return existing;
            }

            var cmd = sqlite.CreateCommand();
            try
            {
                cmd.CommandText = finalSql;
                CopyParameters(_stagingCommand.Parameters, cmd.Parameters);
                cmd.Transaction = (SqliteTransaction?)transaction;
                cmd.CommandTimeout = timeoutSeconds;
                if (cacheable && _preparedCommands.Count < MaxPreparedCommands)
                {
                    cmd.Prepare();
                    _preparedCommands[finalSql] = cmd;
                    cached = true;
                    return cmd;
                }

                cached = false;
                return cmd;
            }
            catch
            {
                cmd.Dispose();
                throw;
            }
        }
        finally
        {
            _stagingCommand.Parameters.Clear();
        }
    }

    private void ReturnWriteCommand(DbCommand command, bool cached, bool faulted)
    {
        var sqlite = (SqliteCommand)command;
        sqlite.Transaction = null;

        if (!cached)
        {
            sqlite.Dispose();
            return;
        }

        if (faulted)
        {
            _preparedCommands.Remove(sqlite.CommandText);
            sqlite.Dispose();
            return;
        }

        // Release bound payloads so large inputs or results are never pinned by cached commands.
        var parameters = sqlite.Parameters;
        for (var i = 0; i < parameters.Count; i++)
        {
            parameters[i].Value = DBNull.Value;
        }
    }

    private void RecoverAfterFailure(DbConnection connection, Exception? exception)
    {
        if (!ReferenceEquals(connection, _writer))
        {
            return;
        }

        if (IsFatal(exception) || connection.State != ConnectionState.Open || !EnsureAutocommit((SqliteConnection)connection))
        {
            ResetWriter();
        }
    }

    private static bool EnsureAutocommit(SqliteConnection connection)
    {
        var handle = connection.Handle;
        if (handle is null || handle.IsInvalid || handle.IsClosed)
        {
            return false;
        }

        if (raw.sqlite3_get_autocommit(handle) != 0)
        {
            return true;
        }

        try
        {
            using var rollback = connection.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
            return raw.sqlite3_get_autocommit(handle) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Detects <c>CREATE TEMP[ORARY] TABLE</c> DDL outside SQL comments (<c>--</c>, <c>/* ... */</c>) and string
    /// literals so comments mentioning temp tables never defeat prepared-command caching.
    /// </summary>
    internal static bool ContainsTempTableDdl(string sql)
    {
        var span = sql.AsSpan();
        var i = 0;
        var prevWord = ReadOnlySpan<char>.Empty;
        while (i < span.Length)
        {
            var c = span[i];
            if (c == '-' && i + 1 < span.Length && span[i + 1] == '-')
            {
                i += 2;
                while (i < span.Length && span[i] != '\n')
                {
                    i++;
                }
                continue;
            }

            if (c == '/' && i + 1 < span.Length && span[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < span.Length && !(span[i] == '*' && span[i + 1] == '/'))
                {
                    i++;
                }
                i = i + 1 < span.Length ? i + 2 : span.Length;
                continue;
            }

            if (c is '\'' or '"')
            {
                var quote = c;
                i++;
                while (i < span.Length)
                {
                    if (span[i] == quote)
                    {
                        if (i + 1 < span.Length && span[i + 1] == quote)
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                prevWord = ReadOnlySpan<char>.Empty;
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                i++;
                while (i < span.Length && (char.IsLetterOrDigit(span[i]) || span[i] == '_'))
                {
                    i++;
                }

                var word = span[start..i];
                if (
                    word.Equals("TABLE", StringComparison.OrdinalIgnoreCase)
                    && (
                        prevWord.Equals("TEMP", StringComparison.OrdinalIgnoreCase)
                        || prevWord.Equals("TEMPORARY", StringComparison.OrdinalIgnoreCase)
                    )
                )
                {
                    return true;
                }

                prevWord = word;
                continue;
            }

            if (!char.IsWhiteSpace(c))
            {
                prevWord = ReadOnlySpan<char>.Empty;
            }

            i++;
        }

        return false;
    }

    private static bool IsFatal(Exception? exception) =>
        exception is OperationCanceledException or SqliteException { SqliteErrorCode: 7 or 10 or 11 or 13 or 14 or 21 or 26 };

    private static void CopyParameters(SqliteParameterCollection source, SqliteParameterCollection destination)
    {
        if (destination.Count == source.Count)
        {
            var aligned = true;
            for (var i = 0; i < source.Count; i++)
            {
                if (!string.Equals(destination[i].ParameterName, source[i].ParameterName, StringComparison.Ordinal))
                {
                    aligned = false;
                    break;
                }
            }

            if (aligned)
            {
                for (var i = 0; i < source.Count; i++)
                {
                    var src = source[i];
                    var dst = destination[i];
                    dst.SqliteType = src.SqliteType;
                    dst.Value = src.Value;
                }
                return;
            }
        }

        destination.Clear();
        for (var i = 0; i < source.Count; i++)
        {
            var src = source[i];
            destination.Add(
                new SqliteParameter
                {
                    ParameterName = src.ParameterName,
                    SqliteType = src.SqliteType,
                    Value = src.Value,
                }
            );
        }
    }

    private void ResetWriter()
    {
        foreach (var cmd in _preparedCommands.Values)
        {
            try
            {
                cmd.Dispose();
            }
            catch
            {
                // Best-effort cleanup while tearing down a broken or closing writer.
            }
        }
        _preparedCommands.Clear();

        var writer = _writer;
        _writer = null;
        if (writer is not null)
        {
            try
            {
                writer.Dispose();
            }
            catch
            {
                // Best-effort cleanup while tearing down a broken or closing writer.
            }
        }
    }

    private void CloseConnections()
    {
        _internalWriteGate.Wait();
        try
        {
            ResetWriter();
        }
        finally
        {
            _internalWriteGate.Release();
        }
    }

    private async ValueTask CloseConnectionsAsync()
    {
        await _internalWriteGate.WaitAsync();
        try
        {
            ResetWriter();
        }
        finally
        {
            _internalWriteGate.Release();
        }
    }

    private void ReleaseSession()
    {
        var shouldClose = false;
        lock (_lifecycleGate)
        {
            if (_activeSessions > 0 && --_activeSessions == 0)
            {
                shouldClose = true;
            }
        }

        if (shouldClose)
        {
            CloseConnections();
        }
    }

    private ValueTask ReleaseSessionAsync()
    {
        var shouldClose = false;
        lock (_lifecycleGate)
        {
            if (_activeSessions > 0 && --_activeSessions == 0)
            {
                shouldClose = true;
            }
        }

        return shouldClose ? CloseConnectionsAsync() : ValueTask.CompletedTask;
    }

    private sealed class SessionLease(SqliteWriteSlot slot) : IOwnedWriteSession
    {
        private int _disposed;

        private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        public ValueTask EnterWriteAsync(CancellationToken ct)
        {
            ThrowIfDisposed();
            return new(slot._internalWriteGate.WaitAsync(ct));
        }

        public void ExitWrite() => slot._internalWriteGate.Release();

        public ValueTask<DbConnection> OpenWriterAsync(CancellationToken ct)
        {
            ThrowIfDisposed();
            return slot.OpenWriterAsync(ct);
        }

        public DbCommand PrepareWriteCommand(
            DbConnection connection,
            DbTransaction? transaction,
            string sql,
            int timeoutSeconds,
            Action<DbCommand> bind,
            out bool cached
        )
        {
            ThrowIfDisposed();
            return slot.PrepareWriteCommand(connection, transaction, sql, timeoutSeconds, bind, out cached);
        }

        public void ReturnWriteCommand(DbCommand command, bool cached, bool faulted) => slot.ReturnWriteCommand(command, cached, faulted);

        public void RecoverAfterFailure(DbConnection connection, Exception? exception) => slot.RecoverAfterFailure(connection, exception);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                slot.ReleaseSession();
            }
        }

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) == 0 ? slot.ReleaseSessionAsync() : ValueTask.CompletedTask;
    }
}
