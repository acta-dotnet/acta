using Acta.SqlServer;
using Acta.Tests.Conformance.SqlServer.Testing;
using Microsoft.Data.SqlClient;
using Xunit;
using static Acta.Tests.Conformance.SqlServer.Testing.ScratchDatabase;

namespace Acta.Tests.Conformance.SqlServer.Features.Schema;

/// <summary>
/// A name compares bytewise whatever the database's collation is. Hungarian_CI_AS calls <c>ccs</c> and <c>cscs</c>
/// equal, so under the database's own collation a tag named one would collide with a tag named the other.
/// </summary>
public sealed class MsSqlNameCollationTests
{
    [Fact]
    public async Task Two_names_the_database_collation_calls_equal_stay_two_names()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = Named();
        var name = new SqlConnectionStringBuilder(database.ConnectionString).InitialCatalog;
        await ExecuteAsync(Master, $"CREATE DATABASE [{name}] COLLATE Hungarian_CI_AS;", ct);
        await SqlServerMigrations.ApplyAsync(database.ConnectionString, cancellationToken: ct);

        // The premise first, in the database's own collation, then the two names under one key.
        Assert.True(await ScalarAsync<bool>(database.ConnectionString, "SELECT CAST(IIF('ccs' = 'cscs', 1, 0) AS bit);", ct));
        await ExecuteAsync(
            database.ConnectionString,
            "INSERT INTO acta.tags (entity_code, entity_id, tag_name) VALUES (4, 1, 'ccs'), (4, 1, 'cscs');",
            ct
        );

        Assert.Equal(1, await ScalarAsync<int>(database.ConnectionString, "SELECT COUNT(*) FROM acta.tags WHERE tag_name = 'ccs';", ct));
    }
}
