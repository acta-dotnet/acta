using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace Acta.Postgres;

/// <summary>
/// PostgreSQL <see cref="ISqlDialect"/>: pooled <see cref="NpgsqlDataSource"/> connections with auto-prepare,
/// generic parameter coercion, and zero-LINQ routine binding.
/// </summary>
internal sealed partial class PostgresDialect : ISqlDialect, IDisposable, IAsyncDisposable
{
    internal static ISqlDialect SharedOutboxInner { get; } = new PostgresDialect();

    private readonly object _ownershipGate = new();
    private readonly ConcurrentDictionary<string, (string EffectiveKey, NpgsqlDataSource Source)> _ownedDataSources = new(
        StringComparer.Ordinal
    );
    private readonly ConcurrentDictionary<(string Schema, string Routine, int Count), CachedRoutine> _routineCommands = new();

    public DbProvider Provider => DbProvider.Postgres;

    public string DialectToken => "pg";

    /// <summary>
    /// YugabyteDB and CockroachDB answer a serialization failure in normal running, also under READ COMMITTED.
    /// YugabyteDB can also refuse COMMIT with XX000 when a read-restart reaches commit. The server does not
    /// apply the transaction, so retrying the owned attempt is safe.
    /// </summary>
    public bool IsTransientConflict(Exception exception) => IsTransientConflictException(exception);

    internal static bool IsTransientConflictException(Exception exception) =>
        exception is PostgresException pg
        && (
            pg.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure
            || (
                pg.SqlState == PostgresErrorCodes.InternalError
                && pg.MessageText?.Contains("Commit of transaction that requires restart is not allowed", StringComparison.Ordinal) == true
            )
        );

    public DbConnection CreateConnection(string connectionString) =>
        string.IsNullOrWhiteSpace(connectionString)
            ? new NpgsqlConnection(connectionString)
            : DataSourceFor(connectionString).CreateConnection();

    internal NpgsqlDataSource DataSourceFor(string connectionString)
    {
        if (_ownedDataSources.TryGetValue(connectionString, out var existing))
        {
            return existing.Source;
        }

        lock (_ownershipGate)
        {
            if (_ownedDataSources.TryGetValue(connectionString, out existing))
            {
                return existing.Source;
            }

            var acquired = PostgresDataSourceCache.Acquire(connectionString);
            _ownedDataSources[connectionString] = acquired;
            return acquired.Source;
        }
    }

    internal static string ApplyAutoPrepareDefault(string connectionString) =>
        PostgresDataSourceCache.ApplyAutoPrepareDefault(connectionString);

    public void Dispose()
    {
        var keys = TakeOwnedKeys();
        if (keys.Length > 0)
        {
            PostgresDataSourceCache.Release(keys);
        }
    }

    public ValueTask DisposeAsync()
    {
        var keys = TakeOwnedKeys();
        return keys.Length > 0 ? PostgresDataSourceCache.ReleaseAsync(keys) : ValueTask.CompletedTask;
    }

    private string[] TakeOwnedKeys()
    {
        lock (_ownershipGate)
        {
            if (_ownedDataSources.IsEmpty)
            {
                return [];
            }

            var keys = new string[_ownedDataSources.Count];
            var i = 0;
            foreach (var entry in _ownedDataSources.Values)
            {
                keys[i++] = entry.EffectiveKey;
            }
            _ownedDataSources.Clear();
            return keys;
        }
    }

    public ValueTask VerifyOwnedConnectionAsync(DbConnection connection, CancellationToken ct) =>
        EnsureCockroachReadCommittedAsync((NpgsqlConnection)connection, ct);

    /// <summary>
    /// Refuses a CockroachDB session whose default isolation level is not READ COMMITTED: under SERIALIZABLE,
    /// CockroachDB ignores <c>FOR SHARE</c> row locks (silently breaking execution fences) and rejects laned enqueues.
    /// Non-CockroachDB servers return immediately with zero round trips.
    /// </summary>
    internal static async ValueTask EnsureCockroachReadCommittedAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        if (!IsCockroachDb(connection))
        {
            return;
        }

        await using var cmd = new NpgsqlCommand("SHOW transaction_isolation", connection);
        var isolation = await cmd.ExecuteScalarAsync(ct) as string;
        if (!string.Equals(isolation, "read committed", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"CockroachDB session transaction_isolation is '{isolation ?? "(unknown)"}', "
                    + "but Acta requires READ COMMITTED on CockroachDB (SERIALIZABLE ignores FOR SHARE execution "
                    + "fences and refuses laned enqueues). Add 'Options=-c default_transaction_isolation=read\\ committed' "
                    + "to the connection string, or set default_transaction_isolation = 'read committed' on the database "
                    + "or role (with cluster setting sql.txn.read_committed_isolation.enabled = true)."
            );
        }
    }

    public bool OwnsConnection(DbConnection connection) => connection is NpgsqlConnection;

    /// <summary>
    /// A block on CockroachDB (which refuses a transaction-local setting in an implicit batch) and on YugabyteDB for
    /// multi-statement inline writes (so each split statement runs with query-layer retries inside one transaction);
    /// none on PostgreSQL. Both servers identify themselves in startup parameters, so the check costs no round trip.
    /// </summary>
    public DbTransaction? BeginInlineWriteTransaction(DbConnection connection, bool multiStatement) =>
        IsCockroachDb(connection) || (multiStatement && IsYugabyteDb(connection)) ? connection.BeginTransaction() : null;

    public bool SplitInlineStatements(DbConnection connection) => IsYugabyteDb(connection);

    private static bool IsCockroachDb(DbConnection connection) =>
        ((NpgsqlConnection)connection).PostgresParameters.ContainsKey("crdb_version");

    private static bool IsYugabyteDb(DbConnection connection) =>
        ((NpgsqlConnection)connection).PostgresParameters.TryGetValue("server_version", out var version)
        && version.Contains("-YB-", StringComparison.OrdinalIgnoreCase);

    public DbParameter CreateParameter(DbParameterSpec spec)
    {
        DbParams.Validate(spec);
        var coercedValue = DbParams.Coerce(spec);
        var parameter = new NpgsqlParameter { ParameterName = "@" + spec.Name, NpgsqlDbType = MapKind(spec) };

        if (spec.Size is { } size)
        {
            parameter.Size = size;
        }

        parameter.Value = coercedValue is byte value ? (object)(short)value : coercedValue;
        return parameter;
    }

    public void ConfigureRoutineCommand(DbCommand command, string schema, string routineName)
    {
        SqlIdentifierSyntax.ValidateBareIdentifier(routineName, nameof(routineName));

        var parameters = command.Parameters;
        var count = parameters.Count;
        var key = (schema, routineName, count);
        string sql;
        if (_routineCommands.TryGetValue(key, out var cached) && cached.Matches(parameters))
        {
            sql = cached.CommandText;
        }
        else
        {
            // PostgreSQL functions returning TABLE are invoked via SELECT *. Store parameters are emitted
            // in insertion order because function arguments are positional; parameter names still select
            // each NpgsqlParameter value during substitution.
            var names = count == 0 ? [] : new string[count];
            var text = new StringBuilder("SELECT * FROM ");
            text.Append(schema);
            text.Append('.');
            text.Append(routineName);
            text.Append('(');
            for (var i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    text.Append(", ");
                }

                var rawName = parameters[i].ParameterName;
                names[i] = rawName;
                var parameterName = rawName.AsSpan().TrimStart('@');
                text.Append('@');
                text.Append(parameterName);
            }
            text.Append(')');

            sql = text.ToString();
            _routineCommands[key] = new CachedRoutine(names, sql);
        }

        command.CommandText = sql;
        command.CommandType = CommandType.Text;
    }

    private sealed record CachedRoutine(string[] ParameterNames, string CommandText)
    {
        public bool Matches(DbParameterCollection parameters)
        {
            for (var i = 0; i < ParameterNames.Length; i++)
            {
                if (!string.Equals(ParameterNames[i], parameters[i].ParameterName, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }
    }

    private static NpgsqlDbType MapKind(DbParameterSpec parameter) =>
        parameter.Kind switch
        {
            DbKind.Boolean => NpgsqlDbType.Boolean,
            DbKind.Byte => NpgsqlDbType.Smallint,
            DbKind.Int16 => NpgsqlDbType.Smallint,
            DbKind.Int32 => NpgsqlDbType.Integer,
            DbKind.Int64 => NpgsqlDbType.Bigint,
            DbKind.Guid => NpgsqlDbType.Uuid,
            DbKind.UtcInstant => NpgsqlDbType.TimestampTz,
            DbKind.AsciiString => NpgsqlDbType.Varchar,
            DbKind.UnicodeString => NpgsqlDbType.Varchar,
            DbKind.BinaryPayload => NpgsqlDbType.Bytea,
            _ => throw new InvalidOperationException($"Unmapped DbKind '{parameter.Kind}' for Postgres parameter '{parameter.Name}'."),
        };
}
