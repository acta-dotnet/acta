using System.Reflection;
using Acta.Tests.Conformance.Sql;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// The dialect's own <c>EnsureMigrations</c> SQL, rendered for a schema name. The
/// migration-history probes build their <c>migrations</c> table from this rather than from a copy, so a probe cannot
/// disagree with the table the real migration runner creates and the preflight then reads.
/// </summary>
internal static class MigrationLedgerDdl
{
    /// <summary>
    /// Idempotent DDL creating the <c>migrations</c> table (and, on the schema-bearing providers, its schema)
    /// for <paramref name="schemaName"/> under the provider selected by <paramref name="dialectToken"/>.
    /// </summary>
    public static string For(string dialectToken, string schemaName) =>
        ProviderSqlResources.Catalog(dialectToken, schemaName).Load("EnsureMigrations");
}
