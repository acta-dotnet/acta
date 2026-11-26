using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using Acta.Tests.Conformance.Sql;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// A spec class's own schema beside the shared one in the test database, migrated by this build on first touch in a
/// process and kept like the shared schema; dropping the test database drops it too. Its name carries the class and the
/// stamp of the provider's baseline migration, so a re-cut baseline gets a fresh schema rather than meeting the old
/// one's history. The facts of a class run one at a time, so no other spec's statement ever meets theirs in it.
/// </summary>
internal sealed class ClassSchema(string schemaName, string connectionString) : IIntegrationSchema
{
    private static readonly ConcurrentDictionary<string, Task> s_migrations = new(StringComparer.Ordinal);

    public string SchemaName => schemaName;

    public string ConnectionString => connectionString;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>The datetime stamp of the provider's baseline migration: the digits between the <c>M</c> and the underscore of its name.</summary>
    private static string BaselineStamp(string dialectToken) =>
        SchemaMigrations.Discover(Assembly.Load(ProviderSqlResources.ProviderAssemblyName(dialectToken)))[0].Name[1..15];

    /// <summary>
    /// The schema of <paramref name="spec"/>, beside <paramref name="shared"/>, with its ledger registered. On SQLite it is
    /// the shared schema itself, since one writer forms no deadlock. A spec that owns its ledger gets a schema of its own on
    /// SQLite too, a second prefix in the shared file, and no ledger is registered in it: the spec writes its own rows, and
    /// the row an earlier run left may be one no read accepts.
    /// </summary>
    public static async ValueTask<IIntegrationSchema> EnsureReadyAsync(
        IConformanceFixture fixture,
        IIntegrationSchema shared,
        Type spec,
        bool ownLedger = false
    )
    {
        if (fixture.DialectToken == "sqlite" && !ownLedger)
        {
            return shared;
        }

        var stem = $"{spec.Name.ToLowerInvariant()}_{BaselineStamp(fixture.DialectToken)}";
        var name = fixture.DialectToken == "sqlite" ? stem : $"{IntegrationConfig.TestSchemaName}_{stem}";
        // A PostgreSQL handle also names its schema on the search path.
        var builder = new DbConnectionStringBuilder { ConnectionString = shared.ConnectionString };
        if (builder.ContainsKey("Search Path"))
        {
            builder["Search Path"] = name;
        }

        var migration = s_migrations.GetOrAdd(name, n => MigrateAsync(fixture, builder.ConnectionString, n, ownLedger));
        try
        {
            await migration;
        }
        catch
        {
            // Only a migration that succeeded is kept, so the class's next fact tries again.
            s_migrations.TryRemove(KeyValuePair.Create(name, migration));
            throw;
        }

        return new ClassSchema(name, builder.ConnectionString);
    }

    private static async Task MigrateAsync(IConformanceFixture fixture, string connectionString, string schemaName, bool ownLedger)
    {
        await fixture.ApplyMigrationsAsync(connectionString, schemaName, CancellationToken.None);
        if (!ownLedger)
        {
            await ActaSharedDatabase.RegisterLedgerAsync(fixture, schemaName);
        }
    }
}
