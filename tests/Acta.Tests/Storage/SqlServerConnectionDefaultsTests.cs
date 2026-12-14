using Acta.SqlServer;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Acta.Tests.Storage;

public sealed class SqlServerConnectionDefaultsTests
{
    private const string Server = "Server=localhost;Initial Catalog=acta_test;Integrated Security=true";

    [Fact]
    public void A_connection_waits_30_seconds_when_the_string_sets_no_timeout()
    {
        using var connection = new SqlServerDialect().CreateConnection(Server);

        Assert.Equal(30, new SqlConnectionStringBuilder(connection.ConnectionString).ConnectTimeout);
    }

    [Theory]
    [InlineData("Connect Timeout=5")]
    [InlineData("Connection Timeout=5")]
    [InlineData("Timeout=5")]
    public void A_timeout_the_string_sets_is_kept_as_written(string timeout)
    {
        var connectionString = $"{Server};{timeout}";

        Assert.Equal(connectionString, SqlServerDialect.ApplyConnectionDefaults(connectionString));
    }

    [Fact]
    public void An_empty_connection_string_makes_an_unopened_connection()
    {
        using var connection = new SqlServerDialect().CreateConnection(string.Empty);

        Assert.IsType<SqlConnection>(connection);
    }
}
