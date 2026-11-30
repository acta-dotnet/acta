using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using Npgsql;

namespace Acta.Postgres;

/// <summary>
/// Waits for every reachable host listed in a multi-host YugabyteDB connection string to load the catalog changes
/// an install just applied, so the next load-balanced query never hits a lagging tserver with <c>42883</c> or
/// <c>42P01</c>.
/// </summary>
internal static class YugabyteCatalogConvergence
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Unique host endpoints named in <paramref name="connectionString"/>, deduplicated by normalized host and port.</summary>
    internal static string[] ParseMultiHostEndpoints(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var rawHost = builder.Host;
        if (string.IsNullOrWhiteSpace(rawHost))
        {
            return [];
        }

        var defaultPort = builder.Port;
        var seen = new HashSet<(string Host, int Port)>();
        var result = new List<string>();
        foreach (var entry in rawHost.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (hostName, port) = SplitHostAndPort(entry);
            if (seen.Add((hostName.ToLowerInvariant(), port ?? defaultPort)))
            {
                result.Add(entry);
            }
        }

        return [.. result];
    }

    /// <summary>
    /// Connection string targeting one <paramref name="host"/> from a multi-host string, unpooled and without host load
    /// balancing, with a short connect timeout so an offline peer does not stall convergence of the reachable cluster.
    /// </summary>
    internal static string BuildSingleHostConnectionString(string connectionString, string host)
    {
        var (hostName, port) = SplitHostAndPort(host);
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Host = hostName,
            LoadBalanceHosts = false,
            TargetSessionAttributes = null,
            Pooling = false,
        };
        if (port is { } explicitPort)
        {
            builder.Port = explicitPort;
        }

        builder.Timeout = builder.Timeout is > 0 and < 5 ? builder.Timeout : 5;
        return builder.ConnectionString;
    }

    /// <summary>
    /// Waits for every reachable listed host on a multi-host YugabyteDB cluster to observe <paramref name="targetCatalogVersion"/>
    /// and pass <paramref name="isReadyAsync"/>. Fails when no listed host is reachable or a reachable host stays stale past
    /// <see cref="Timeout"/>.
    /// </summary>
    internal static async Task WaitForClusterAsync(
        string connectionString,
        string[] hosts,
        long? targetCatalogVersion,
        Func<NpgsqlConnection, int, CancellationToken, Task<bool>> isReadyAsync,
        string targetDescription,
        CancellationToken ct
    )
    {
        if (hosts.Length <= 1)
        {
            return;
        }

        var peerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        (bool Reached, Exception? UnavailableError)[] results;
        try
        {
            var tasks = hosts
                .Select(host =>
                    WaitForHostAsync(connectionString, host, targetCatalogVersion, isReadyAsync, targetDescription, peerCts, ct)
                )
                .ToArray();
            try
            {
                results = await Task.WhenAll(tasks);
            }
            catch when (!ct.IsCancellationRequested)
            {
                // Cancelling sibling waits raises secondary OperationCanceledExceptions; surface the root cause instead.
                var root = tasks
                    .Where(static t => t.IsFaulted)
                    .SelectMany(static t => t.Exception!.InnerExceptions)
                    .FirstOrDefault(static e => e is not OperationCanceledException);
                if (root is not null)
                {
                    ExceptionDispatchInfo.Capture(root).Throw();
                }

                throw;
            }
        }
        finally
        {
            peerCts.Dispose();
        }

        if (results.All(static r => !r.Reached))
        {
            var lastError = results.Select(static r => r.UnavailableError).LastOrDefault(static e => e is not null);
            throw new InvalidOperationException(
                $"No YugabyteDB host listed in the connection string could be reached to verify {targetDescription}.",
                lastError
            );
        }
    }

    internal static bool IsTransientCatalogLag(PostgresException ex) =>
        ex.SqlState
            is PostgresErrorCodes.UndefinedTable
                or PostgresErrorCodes.InvalidSchemaName
                or PostgresErrorCodes.UndefinedFunction
                or PostgresErrorCodes.SerializationFailure;

    /// <summary>
    /// True for transport or server-shutdown failures that mean a peer host is down or restarting during connect, and
    /// false for TLS, authentication, or SQL errors so misconfiguration is never silently skipped.
    /// </summary>
    internal static bool IsPeerUnavailable(Exception ex) => IsPeerTransportFailure(ex, treatTimeoutAsUnavailable: true);

    /// <summary>
    /// True when an already-connected peer drops or shuts down mid-poll; query timeouts on a connected peer return false
    /// so a slow or stuck stale host is never silently treated as unreachable.
    /// </summary>
    internal static bool IsPeerDisconnected(Exception ex) => IsPeerTransportFailure(ex, treatTimeoutAsUnavailable: false);

    private static bool IsPeerTransportFailure(Exception ex, bool treatTimeoutAsUnavailable)
    {
        if (ex is PostgresException pg)
        {
            return pg.SqlState
                is PostgresErrorCodes.AdminShutdown
                    or PostgresErrorCodes.CrashShutdown
                    or PostgresErrorCodes.CannotConnectNow;
        }

        if (ex is TimeoutException)
        {
            return treatTimeoutAsUnavailable;
        }

        if (ex is not NpgsqlException)
        {
            return false;
        }

        var sawTransport = false;
        for (var current = ex.InnerException; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return false;
            }

            if (!treatTimeoutAsUnavailable && (current is TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut }))
            {
                return false;
            }

            if (
                current is SocketException or EndOfStreamException or IOException
                || (treatTimeoutAsUnavailable && current is TimeoutException)
            )
            {
                sawTransport = true;
            }
        }

        return sawTransport;
    }

    /// <summary>
    /// Reads the authoritative YugabyteDB catalog version on the connection that just applied DDL, inside its own
    /// transient retry so a probe conflict never propagates back into an outer DDL retry loop.
    /// </summary>
    internal static async Task<long?> ReadCatalogVersionWithRetryAsync(NpgsqlConnection conn, int retryAttempts, CancellationToken ct)
    {
        try
        {
            return await DeadlockRetry.RunAsync(
                async token =>
                    await TryReadMasterCatalogVersionAsync(conn, SchemaMigrations.CommandTimeoutSeconds, token)
                    ?? await TryReadLocalCatalogVersionAsync(conn, SchemaMigrations.CommandTimeoutSeconds, token),
                new PostgresDialect().IsTransientConflict,
                retryAttempts,
                ct
            );
        }
        catch (PostgresException ex) when (new PostgresDialect().IsTransientConflict(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Waits on <paramref name="conn"/> until its backend local catalog version catches up to YB-Master's current version,
    /// so a peer waking up from an installer lock on a multi-host YugabyteDB cluster never probes a stale catalog cache.
    /// </summary>
    internal static async Task WaitForLocalCatalogAsync(NpgsqlConnection conn, System.Data.Common.DbTransaction? tx, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var master = await TryReadMasterCatalogVersionAsync(conn, SchemaMigrations.CommandTimeoutSeconds, ct, tx);
        if (master is not { } expected)
        {
            return;
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var local = await TryReadLocalCatalogVersionAsync(conn, SchemaMigrations.CommandTimeoutSeconds, ct, tx);
            if (local is not { } actual || actual >= expected)
            {
                return;
            }

            if (Stopwatch.GetElapsedTime(started) >= Timeout)
            {
                return;
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    internal static async Task<long?> TryReadLocalCatalogVersionAsync(
        NpgsqlConnection conn,
        int commandTimeoutSeconds,
        CancellationToken ct,
        System.Data.Common.DbTransaction? tx = null
    )
    {
        try
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT local_catalog_version FROM yb_pg_stat_get_backend_local_catalog_version(pg_backend_pid())",
                conn,
                tx as NpgsqlTransaction
            )
            {
                CommandTimeout = commandTimeoutSeconds,
            };
            var value = await cmd.ExecuteScalarAsync(ct);
            return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedFunction or PostgresErrorCodes.InsufficientPrivilege)
        {
            return null;
        }
    }

    internal static async Task<long?> TryReadMasterCatalogVersionAsync(
        NpgsqlConnection conn,
        int commandTimeoutSeconds,
        CancellationToken ct,
        System.Data.Common.DbTransaction? tx = null
    )
    {
        try
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT COALESCE((SELECT current_version FROM pg_yb_catalog_version WHERE db_oid = (SELECT oid FROM pg_database WHERE datname = current_database())), (SELECT MAX(current_version) FROM pg_yb_catalog_version))",
                conn,
                tx as NpgsqlTransaction
            )
            {
                CommandTimeout = commandTimeoutSeconds,
            };
            var value = await cmd.ExecuteScalarAsync(ct);
            return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InsufficientPrivilege)
        {
            return null;
        }
    }

    private static async Task<(bool Reached, Exception? UnavailableError)> WaitForHostAsync(
        string connectionString,
        string host,
        long? targetCatalogVersion,
        Func<NpgsqlConnection, int, CancellationToken, Task<bool>> isReadyAsync,
        string targetDescription,
        CancellationTokenSource peerCts,
        CancellationToken callerCt
    )
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(peerCts.Token);
        deadlineCts.CancelAfter(Timeout);
        var probeCt = deadlineCts.Token;
        var started = Stopwatch.GetTimestamp();

        var nodeConnectionString = BuildSingleHostConnectionString(connectionString, host);
        await using var conn = new NpgsqlConnection(nodeConnectionString);
        try
        {
            await conn.OpenAsync(probeCt);
        }
        catch (Exception ex) when (!peerCts.IsCancellationRequested && IsPeerUnavailable(ex))
        {
            // A down or unreachable peer cannot serve routed queries and fetches the latest catalog when it restarts.
            return (false, ex);
        }
        catch (OperationCanceledException) when (!peerCts.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            return (false, new TimeoutException($"Timed out connecting to YugabyteDB host '{host}'."));
        }
        catch
        {
            if (!callerCt.IsCancellationRequested)
            {
                await peerCts.CancelAsync();
            }

            throw;
        }

        while (true)
        {
            callerCt.ThrowIfCancellationRequested();
            peerCts.Token.ThrowIfCancellationRequested();
            var remaining = Timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                await peerCts.CancelAsync();
                throw new TimeoutException(
                    $"YugabyteDB host '{host}' did not observe {targetDescription} within {(int)Timeout.TotalSeconds} s."
                );
            }

            var commandTimeoutSeconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
            try
            {
                var versionReady =
                    targetCatalogVersion is not { } expectedVersion
                    || await TryReadLocalCatalogVersionAsync(conn, commandTimeoutSeconds, probeCt) is not { } actualVersion
                    || actualVersion >= expectedVersion;
                if (versionReady && await isReadyAsync(conn, commandTimeoutSeconds, probeCt))
                {
                    return (true, null);
                }
            }
            catch (PostgresException ex) when (IsTransientCatalogLag(ex)) { }
            catch (Exception ex) when (!peerCts.IsCancellationRequested && IsPeerDisconnected(ex))
            {
                return (false, ex);
            }
            catch (OperationCanceledException) when (!peerCts.IsCancellationRequested && deadlineCts.IsCancellationRequested)
            {
                await peerCts.CancelAsync();
                throw new TimeoutException(
                    $"YugabyteDB host '{host}' did not observe {targetDescription} within {(int)Timeout.TotalSeconds} s."
                );
            }
            catch
            {
                if (!callerCt.IsCancellationRequested)
                {
                    await peerCts.CancelAsync();
                }

                throw;
            }

            try
            {
                await Task.Delay(PollInterval, probeCt);
            }
            catch (OperationCanceledException) when (!peerCts.IsCancellationRequested && deadlineCts.IsCancellationRequested)
            {
                await peerCts.CancelAsync();
                throw new TimeoutException(
                    $"YugabyteDB host '{host}' did not observe {targetDescription} within {(int)Timeout.TotalSeconds} s."
                );
            }
        }
    }

    /// <summary>Splits <paramref name="endpoint"/> into its host name (without IPv6 brackets) and optional explicit port.</summary>
    private static (string Host, int? Port) SplitHostAndPort(string endpoint)
    {
        if (endpoint.Length > 0 && endpoint[0] == '[')
        {
            var close = endpoint.IndexOf(']', StringComparison.Ordinal);
            if (close > 1)
            {
                var hostPart = endpoint[1..close];
                if (
                    close + 1 < endpoint.Length
                    && endpoint[close + 1] == ':'
                    && int.TryParse(endpoint.AsSpan(close + 2), NumberStyles.None, CultureInfo.InvariantCulture, out var ipv6Port)
                )
                {
                    return (hostPart, ipv6Port);
                }

                return (hostPart, null);
            }
        }

        var firstColon = endpoint.IndexOf(':', StringComparison.Ordinal);
        if (
            firstColon > 0
            && firstColon == endpoint.LastIndexOf(':')
            && int.TryParse(endpoint.AsSpan(firstColon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
        )
        {
            return (endpoint[..firstColon], port);
        }

        return (endpoint, null);
    }
}
