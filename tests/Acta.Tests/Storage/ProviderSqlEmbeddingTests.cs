using System.Reflection;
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
        var assemblyName = provider.GetName().Name!;
        var migrationsBundle = assemblyName + SqlResourceBundle.MigrationsSuffix;
        var operationsBundle = assemblyName + SqlResourceBundle.OperationsSuffix;

        Assert.Equal(
            new[] { migrationsBundle, operationsBundle }.Order(StringComparer.Ordinal),
            provider.GetManifestResourceNames().Order(StringComparer.Ordinal)
        );

        var expectedMigrations = ProviderSqlResources
            .Enumerate(dialect, includeMigrations: true)
            .Where(file => file.LogicalPath.StartsWith("Migrations/", StringComparison.Ordinal))
            .ToDictionary(file => $"{assemblyName}.{file.LogicalPath.Replace('/', '.')}", file => file.Sql);
        var expectedOperations = ProviderSqlResources
            .Enumerate(dialect, includeMigrations: false)
            .Where(file => !file.LogicalPath.Contains(".routine.", StringComparison.Ordinal))
            .ToDictionary(file => $"{assemblyName}.{file.LogicalPath.Replace('/', '.')}", file => file.Sql);

        AssertBundleMatches(provider, migrationsBundle, expectedMigrations);
        AssertBundleMatches(provider, operationsBundle, expectedOperations);
    }

    [Fact]
    public void Acta_embeds_no_sql()
    {
        Assert.DoesNotContain(typeof(DbSession).Assembly.GetManifestResourceNames(), name =>
            name.Contains(".sql", StringComparison.Ordinal) || name.EndsWith(".bundle", StringComparison.Ordinal)
        );
    }

    private static void AssertBundleMatches(Assembly provider, string bundleName, Dictionary<string, string> expected)
    {
        var actual = SqlResourceBundle.Read(provider, bundleName).ToDictionary(e => e.LogicalName, e => e.Content, StringComparer.Ordinal);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, sql) in expected)
        {
            Assert.Equal(sql, actual[name]);
        }
    }
}
