using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Emit;

/// <summary>
/// A published script takes the installer lock the bootstrap of its schema takes. SQL Server's names the key, so a script
/// relocated the way its header says, by replacing the schema name throughout, keeps excluding the new schema's bootstrap.
/// PostgreSQL's takes the key's number, which its header says no relocation moves.
/// </summary>
public sealed partial class ProvisionScriptLockKeyTests
{
    [Fact]
    public void A_relocated_mssql_script_takes_the_lock_its_schema_bootstrap_takes()
    {
        var relocated = SchemaWord().Replace(Published("schema-mssql.sql"), "billing_ops");

        Assert.Contains($"'{AcquireSchemaLockHandler.LockKey("billing_ops")}'", relocated, StringComparison.Ordinal);
    }

    [Fact]
    public void The_pg_script_takes_the_number_its_schema_bootstrap_takes() =>
        Assert.Contains(
            $"pg_advisory_xact_lock(CAST({AdvisoryLockKey.Of(AcquireSchemaLockHandler.LockKey("acta"))} AS BIGINT));",
            Published("schema-pg.sql"),
            StringComparison.Ordinal
        );

    private static string Published(string script) =>
        File.ReadAllText(Path.Combine(IntegrationConfig.FindRepoRoot(), "docs", "reference", script));

    [GeneratedRegex(@"\bacta\b")]
    private static partial Regex SchemaWord();
}
