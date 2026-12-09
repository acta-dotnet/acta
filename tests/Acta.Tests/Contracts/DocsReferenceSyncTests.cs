using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Contracts;

/// <summary>
/// Keeps repository documentation synchronized with generated artifacts and shipped migrations: every file
/// under <c>docs/reference/</c> is indexed in <c>CONTRIBUTING.md</c>, every migration stem named in
/// <c>docs/operator-guide.md</c> matches the shipped baseline across all three providers, and
/// <c>llms.txt</c> stays identical to <c>site/llms.txt</c>.
/// </summary>
public sealed partial class DocsReferenceSyncTests
{
    [Fact]
    public void Every_file_in_docs_reference_is_listed_in_contributing_generated_files_table()
    {
        var repoRoot = IntegrationConfig.FindRepoRoot();
        var contributing = File.ReadAllText(Path.Combine(repoRoot, "CONTRIBUTING.md"));
        var referenceDir = Path.Combine(repoRoot, "docs", "reference");
        var files = Directory.EnumerateFiles(referenceDir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();

        Assert.NotEmpty(files);
        var missing = new List<string>();
        foreach (var file in files)
        {
            if (file is null)
            {
                continue;
            }

            // schema-{pg,cockroach,mssql,sqlite}.sql may be listed either individually or in brace-expansion form.
            var listed =
                contributing.Contains(file, StringComparison.Ordinal)
                || (
                    Acta.Emit.Features.Docs.ProvisionScriptEmitter.Scripts.Any(s => file == $"schema-{s}.sql")
                    && contributing.Contains("schema-{pg,cockroach,mssql,sqlite}.sql", StringComparison.Ordinal)
                );
            if (!listed)
            {
                missing.Add($"docs/reference/{file} is missing from CONTRIBUTING.md Generated files table.");
            }
        }

        Assert.True(missing.Count == 0, string.Join("\n", missing));
    }

    [Fact]
    public void Operator_guide_migration_stems_match_shipped_migrations_across_all_providers()
    {
        var repoRoot = IntegrationConfig.FindRepoRoot();
        var pg = MigrationStems(repoRoot, "Acta.Postgres");
        var mssql = MigrationStems(repoRoot, "Acta.SqlServer");
        var sqlite = MigrationStems(repoRoot, "Acta.Sqlite");

        Assert.NotEmpty(pg);
        Assert.Equal(pg, mssql);
        Assert.Equal(pg, sqlite);

        var guide = File.ReadAllText(Path.Combine(repoRoot, "docs", "operator-guide.md"));
        var stemsInGuide = MigrationStemRegex().Matches(guide).Select(m => m.Value).Distinct(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(stemsInGuide);

        var pgSet = pg.ToHashSet(StringComparer.Ordinal);
        var stale = stemsInGuide.Where(stem => !pgSet.Contains(stem)).ToList();
        Assert.True(
            stale.Count == 0,
            $"docs/operator-guide.md names stale migration stem(s): {string.Join(", ", stale)}. Shipped: {string.Join(", ", pg)}."
        );
    }

    [Fact]
    public void Root_and_site_llms_txt_are_identical()
    {
        var repoRoot = IntegrationConfig.FindRepoRoot();
        var rootText = Normalize(File.ReadAllText(Path.Combine(repoRoot, "llms.txt")));
        var siteText = Normalize(File.ReadAllText(Path.Combine(repoRoot, "site", "llms.txt")));

        Assert.Equal(rootText, siteText);
    }

    private static string[] MigrationStems(string repoRoot, string provider) =>
        [
            .. Directory
                .EnumerateFiles(Path.Combine(repoRoot, "src", provider, "Migrations"), "*.sql")
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>()
                .Order(StringComparer.Ordinal),
        ];

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    [GeneratedRegex(@"M\d{14}_[a-z0-9_]+")]
    private static partial Regex MigrationStemRegex();
}
