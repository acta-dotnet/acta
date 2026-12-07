using Acta.Verify;
using Xunit;

namespace Acta.Verify.Tests;

public sealed class SchemaUpgradeCaseTests
{
    [Theory]
    [InlineData("pg", "b_test", "ALTER TABLE b_test.jobs ADD COLUMN IF NOT EXISTS", "DO $guard$")]
    [InlineData("yugabyte", "b_test", "ALTER TABLE b_test.jobs ADD COLUMN IF NOT EXISTS", "DO $guard$")]
    [InlineData("mssql", "b_test", "IF COL_LENGTH(N'b_test.jobs'", "IF OBJECT_ID(N'b_test.ck_jobs_upgrade_probe_note', N'C') IS NULL")]
    [InlineData("sqlite", "acta", "ALTER TABLE main.acta_jobs ADD COLUMN", "ON acta_jobs")]
    public void Additive_migration_renders_provider_guarded_ddl_and_sha256_hash(
        string provider,
        string schema,
        string expectedColumnDdl,
        string expectedConstraintOrIndexDdl
    )
    {
        var template = SchemaUpgradeCase.TemplateFor(provider);
        var hash = SchemaUpgradeCase.ContentHashFor(provider);
        Assert.Equal(64, hash.Length);
        Assert.All(hash, c => Assert.True(char.IsAsciiHexDigitLower(c)));

        var batches = SchemaUpgradeCase.RenderBatches(provider, schema, template, hash);
        Assert.NotEmpty(batches);
        var joined = string.Join("\n---\n", batches);
        Assert.Contains(expectedColumnDdl, joined, StringComparison.Ordinal);
        Assert.Contains(expectedConstraintOrIndexDdl, joined, StringComparison.Ordinal);
        Assert.Contains(SchemaUpgradeCase.MigrationName, joined, StringComparison.Ordinal);
        Assert.Contains($"'{hash}'", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("{{schema}}", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("{{content_hash}}", joined, StringComparison.Ordinal);

        if (provider == "mssql")
        {
            // SQL Server compiles each batch before executing IF COL_LENGTH, so ADD COLUMN and ADD CONSTRAINT/INDEX must be separate batches.
            Assert.True(batches.Length >= 5);
        }

        var replayBatches = SchemaUpgradeCase.RenderBatches(provider, schema, SchemaUpgradeCase.GuardReplayTemplateFor(provider), hash);
        Assert.NotEmpty(replayBatches);
        if (provider == "sqlite")
        {
            Assert.DoesNotContain("ALTER TABLE", string.Join('\n', replayBatches), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Schema_upgrade_runs_on_primary_providers_and_skips_cockroach_explicitly()
    {
        foreach (var suite in new[] { "check", "release" })
        {
            var plan = Protocol.Plan(suite, Protocol.AllProviders, 1729, ["schema-upgrade"]);
            Protocol.Validate(plan);
            var scenario = plan.Scenario("schema-upgrade");
            Assert.Equal("schema-upgrade", scenario.Runner);
            Assert.All(Protocol.AllProviders, p => Assert.Null(ScenarioRunner.Unwritten(scenario, p)));
            Assert.NotNull(ScenarioRunner.Unwritten(scenario, "cockroach"));
            Assert.NotNull(ScenarioRunner.Unwritten(scenario, "cockroach-cluster"));
            Assert.Throws<NotSupportedException>(() => SchemaUpgradeCase.TemplateFor("cockroach"));
            Assert.Throws<NotSupportedException>(() => SchemaUpgradeCase.TemplateFor("cockroach-cluster"));
        }
    }
}
