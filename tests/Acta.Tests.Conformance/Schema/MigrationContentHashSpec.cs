using System.Security.Cryptography;
using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Schema;

/// <summary>
/// Conformance: the migration runner records, on each history row it writes, the SHA-256 of the migration file as
/// shipped, so a row with a hash names exactly the file that ran. The shared <c>acta_test</c> schema was applied by the
/// runner; a script applied by hand leaves the column null, which each provider's provisioning-script spec holds.
/// </summary>
[ConformanceSpec(
    "schema.migration-content-hash",
    "The runner records the hash of each migration file it applies",
    Area = "Schema",
    Contract = "Each history row the migration runner writes holds the lowercase hex SHA-256 of the migration file as shipped, its line endings made LF."
)]
public sealed class MigrationContentHashSpec : IntegrationSpec<ConformanceFixture>
{
    [Fact(DisplayName = "Each migration the runner applied holds the SHA-256 of its file in the repository, line endings made LF")]
    public async Task The_runner_records_the_hash_of_the_shipped_file()
    {
        var ct = TestContext.Current.CancellationToken;
        var provider = ProviderSqlResources.ProviderAssemblyName(Fixture.DialectToken);
        var migrations = Path.Combine(IntegrationConfig.FindRepoRoot(), "src", provider, "Migrations");
        var expected = SchemaMigrations
            .Discover(ProviderSqlResources.ProviderAssembly(Fixture.DialectToken))
            .Select(m => (m.Name, HashOfFile(Path.Combine(migrations, m.Name + ".sql"))));

        await using var connection = await Fixture.OpenConnectionAsync(Schema.ConnectionString, ct);
        await using var read = connection.CreateCommand();
        read.CommandText =
            $"SELECT name, content_hash FROM {SchemaQualifier.Qualify(Fixture.DialectToken, Schema.SchemaName, "migrations")} ORDER BY name";
        var recorded = new List<(string, string)>();
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                recorded.Add((reader.GetString(0), reader.IsDBNull(1) ? "null" : reader.GetString(1)));
            }
        }

        Assert.Equal(expected, recorded);
        Assert.All(recorded, row => Assert.Matches("^[0-9a-f]{64}$", row.Item2));
    }

    // The repository's file, hashed here rather than by the runner's own code: its UTF-8 bytes with CRLF made LF.
    private static string HashOfFile(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(path).Replace("\r\n", "\n"))));
}
