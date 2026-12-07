using System.IO;
using System.Net.Sockets;
using System.Security.Authentication;
using Acta.Postgres;
using Npgsql;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// Pins the multi-host parsing, per-host connection-string shaping, and error classification behind
/// <see cref="YugabyteCatalogConvergence"/>'s post-migration visibility wait.
/// </summary>
public sealed class PostgresSchemaMigratorHostTests
{
    [Fact]
    public void Multi_host_endpoints_are_split_trimmed_and_deduplicated_in_order()
    {
        var hosts = YugabyteCatalogConvergence.ParseMultiHostEndpoints(
            "Host=127.0.0.1:5441, 127.0.0.1:5442 , 127.0.0.1:5441,127.0.0.1:5443;Database=acta;Username=yugabyte"
        );

        Assert.Equal(["127.0.0.1:5441", "127.0.0.1:5442", "127.0.0.1:5443"], hosts);
    }

    [Fact]
    public void Duplicate_case_differing_hosts_collapse_to_a_single_endpoint()
    {
        var hosts = YugabyteCatalogConvergence.ParseMultiHostEndpoints("Host=YB-Node1,yb-node1;Port=5433;Database=acta;Username=yugabyte");

        Assert.Equal(["YB-Node1"], hosts);
    }

    [Fact]
    public void Implicit_and_explicit_default_port_duplicates_collapse_to_one_endpoint()
    {
        var hosts = YugabyteCatalogConvergence.ParseMultiHostEndpoints(
            "Host=yb1,yb1:5433,yb2:5434;Port=5433;Database=acta;Username=yugabyte"
        );

        Assert.Equal(["yb1", "yb2:5434"], hosts);
    }

    [Fact]
    public void Single_host_connection_string_for_port_qualified_host_sets_port_and_clears_balancing_and_pooling()
    {
        var single = YugabyteCatalogConvergence.BuildSingleHostConnectionString(
            "Host=127.0.0.1:5441,127.0.0.1:5442;Port=5433;Load Balance Hosts=true;Target Session Attributes=read-write;Timeout=30;Database=acta;Username=yugabyte",
            "127.0.0.1:5442"
        );

        var parsed = new NpgsqlConnectionStringBuilder(single);
        Assert.Equal("127.0.0.1", parsed.Host);
        Assert.Equal(5442, parsed.Port);
        Assert.False(parsed.LoadBalanceHosts);
        Assert.Null(parsed.TargetSessionAttributes);
        Assert.False(parsed.Pooling);
        Assert.Equal(5, parsed.Timeout);
        Assert.Equal("acta", parsed.Database);

        using var conn = new NpgsqlConnection(single);
        Assert.Equal("acta", conn.Database);
    }

    [Fact]
    public void Single_host_connection_string_for_bare_host_preserves_port_and_shorter_timeout()
    {
        var single = YugabyteCatalogConvergence.BuildSingleHostConnectionString(
            "Host=yb1,yb2;Port=5433;Load Balance Hosts=true;Timeout=2;Database=acta;Username=yugabyte",
            "yb2"
        );

        var parsed = new NpgsqlConnectionStringBuilder(single);
        Assert.Equal("yb2", parsed.Host);
        Assert.Equal(5433, parsed.Port);
        Assert.Equal(2, parsed.Timeout);
        Assert.False(parsed.LoadBalanceHosts);
        Assert.False(parsed.Pooling);

        using var conn = new NpgsqlConnection(single);
        Assert.Equal("acta", conn.Database);
    }

    [Fact]
    public void Single_host_connection_string_supports_ipv6_with_and_without_port()
    {
        var withPort = YugabyteCatalogConvergence.BuildSingleHostConnectionString(
            "Host=[::1]:5441,[::1]:5442;Port=5433;Database=acta;Username=yugabyte",
            "[::1]:5442"
        );
        var bareIpv6 = YugabyteCatalogConvergence.BuildSingleHostConnectionString(
            "Host=::1,fe80::1;Port=5433;Database=acta;Username=yugabyte",
            "::1"
        );

        var parsedWithPort = new NpgsqlConnectionStringBuilder(withPort);
        Assert.Equal("::1", parsedWithPort.Host);
        Assert.Equal(5442, parsedWithPort.Port);
        using var connWithPort = new NpgsqlConnection(withPort);
        Assert.Equal("acta", connWithPort.Database);

        var parsedBare = new NpgsqlConnectionStringBuilder(bareIpv6);
        Assert.Equal("::1", parsedBare.Host);
        Assert.Equal(5433, parsedBare.Port);
        using var connBare = new NpgsqlConnection(bareIpv6);
        Assert.Equal("acta", connBare.Database);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UndefinedTable)]
    [InlineData(PostgresErrorCodes.InvalidSchemaName)]
    [InlineData(PostgresErrorCodes.UndefinedFunction)]
    [InlineData(PostgresErrorCodes.SerializationFailure)]
    public void Transient_catalog_lag_codes_are_classified_retryable(string sqlState) =>
        Assert.True(YugabyteCatalogConvergence.IsTransientCatalogLag(new PostgresException("lag", "ERROR", "ERROR", sqlState)));

    [Theory]
    [InlineData(PostgresErrorCodes.InsufficientPrivilege)]
    [InlineData(PostgresErrorCodes.InvalidPassword)]
    [InlineData(PostgresErrorCodes.SyntaxError)]
    public void Non_lag_errors_are_not_retried_during_catalog_convergence(string sqlState) =>
        Assert.False(YugabyteCatalogConvergence.IsTransientCatalogLag(new PostgresException("err", "ERROR", "ERROR", sqlState)));

    [Theory]
    [InlineData(PostgresErrorCodes.AdminShutdown)]
    [InlineData(PostgresErrorCodes.CrashShutdown)]
    [InlineData(PostgresErrorCodes.CannotConnectNow)]
    public void Server_shutdown_errors_classify_peer_as_unavailable(string sqlState) =>
        Assert.True(YugabyteCatalogConvergence.IsPeerUnavailable(new PostgresException("down", "FATAL", "FATAL", sqlState)));

    [Fact]
    public void Transport_errors_classify_peer_as_unavailable_while_tls_and_auth_errors_do_not()
    {
        Assert.True(YugabyteCatalogConvergence.IsPeerUnavailable(new TimeoutException("timed out")));
        Assert.True(YugabyteCatalogConvergence.IsPeerUnavailable(new NpgsqlException("refused", new SocketException())));
        Assert.True(YugabyteCatalogConvergence.IsPeerUnavailable(new NpgsqlException("reset", new IOException())));
        Assert.False(YugabyteCatalogConvergence.IsPeerUnavailable(new NpgsqlException("tls", new AuthenticationException("cert"))));
        Assert.False(
            YugabyteCatalogConvergence.IsPeerUnavailable(
                new PostgresException("auth", "FATAL", "FATAL", PostgresErrorCodes.InvalidPassword)
            )
        );
        Assert.False(YugabyteCatalogConvergence.IsPeerUnavailable(new NpgsqlException("generic")));
    }

    [Fact]
    public void Connected_peer_timeouts_are_not_treated_as_disconnects()
    {
        Assert.False(YugabyteCatalogConvergence.IsPeerDisconnected(new TimeoutException("read timed out")));
        Assert.False(YugabyteCatalogConvergence.IsPeerDisconnected(new NpgsqlException("read", new TimeoutException("read timed out"))));
        Assert.False(
            YugabyteCatalogConvergence.IsPeerDisconnected(
                new NpgsqlException("read", new IOException("io", new SocketException((int)SocketError.TimedOut)))
            )
        );
        Assert.True(
            YugabyteCatalogConvergence.IsPeerDisconnected(
                new NpgsqlException("drop", new SocketException((int)SocketError.ConnectionReset))
            )
        );
        Assert.True(
            YugabyteCatalogConvergence.IsPeerDisconnected(
                new PostgresException("shutdown", "FATAL", "FATAL", PostgresErrorCodes.AdminShutdown)
            )
        );
    }

    [Fact]
    public void Stale_auto_prepared_result_type_error_is_retryable_while_other_0A000_errors_are_not()
    {
        var byRoutine = new PostgresException(
            "cached plan must not change result type",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.FeatureNotSupported,
            routine: "RevalidateCachedQuery"
        );
        var byMessage = new PostgresException(
            "cached plan must not change result type",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.FeatureNotSupported
        );
        var unrelatedFeatureNotSupported = new PostgresException(
            "cannot truncate a table referenced in a foreign key constraint",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.FeatureNotSupported,
            routine: "ExecuteTruncate"
        );

        Assert.True(PostgresDialect.IsTransientConflictException(byRoutine));
        Assert.True(PostgresDialect.IsTransientConflictException(byMessage));
        Assert.False(PostgresDialect.IsTransientConflictException(unrelatedFeatureNotSupported));
    }
}
