using System.IO.Compression;
using Acta.Tests.Conformance.Sql;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>The build's side of the SQL catalog: a host carries the SQL of the one dialect whose provider it references.</summary>
public sealed class ProviderSqlEmbeddingTests
{
    [Theory]
    [InlineData("pg")]
    [InlineData("mssql")]
    [InlineData("sqlite")]
    public void A_provider_embeds_every_inline_file_and_migration_of_its_dialect_and_each_inflates_to_the_file(string dialect)
    {
        var provider = ProviderSqlResources.ProviderAssembly(dialect);
        var files = ProviderSqlResources
            .Enumerate(dialect, includeMigrations: true)
            .Where(file => !file.LogicalPath.Contains(".routine.", StringComparison.Ordinal))
            .ToDictionary(file => $"{provider.GetName().Name}.{file.LogicalPath.Replace('/', '.')}", file => file.Sql);

        Assert.Equal(files.Keys.Order(StringComparer.Ordinal), provider.GetManifestResourceNames().Order(StringComparer.Ordinal));
        foreach (var (resource, sql) in files)
        {
            using var stream = provider.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(new DeflateStream(stream, CompressionMode.Decompress));
            Assert.Equal(sql, reader.ReadToEnd());
        }
    }

    [Fact]
    public void Acta_embeds_no_sql()
    {
        Assert.DoesNotContain(typeof(DbSession).Assembly.GetManifestResourceNames(), name =>
            name.Contains(".sql", StringComparison.Ordinal)
        );
    }
}
