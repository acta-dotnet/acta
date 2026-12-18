using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Learn;

/// <summary>
/// A database with no ledger name prints a ref bare, so a how-to on one writes the ref as it is. <c>.Bare</c> stands
/// only in a how-to that names a ledger, where a ref prints its address.
/// </summary>
public sealed class HowToRefTextTests
{
    [Fact(DisplayName = "A how-to that names no ledger never writes .Bare")]
    public void A_how_to_that_names_no_ledger_never_writes_Bare()
    {
        var learn = Path.Combine(IntegrationConfig.FindRepoRoot(), "learn");
        var offenders = Directory
            .EnumerateFiles(learn, "*.*", SearchOption.AllDirectories)
            .Where(static path => path.EndsWith(".cs", StringComparison.Ordinal) || path.EndsWith(".md", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(learn, path).Replace('\\', '/'))
            .Where(static path => !path.Contains("/bin/", StringComparison.Ordinal) && !path.Contains("/obj/", StringComparison.Ordinal))
            // A how-to is the second folder: its category, or tutorials, is the first.
            .Where(static path => path.Split('/').Length > 2)
            .GroupBy(static path => string.Join('/', path.Split('/').Take(2)))
            .Select(howTo => howTo.Select(path => (Path: path, Text: File.ReadAllText(Path.Combine(learn, path)))).ToList())
            .Where(static files => !files.Any(static file => NamesLedger(file.Text)))
            .SelectMany(static files => files.Where(static file => file.Text.Contains(".Bare", StringComparison.Ordinal)))
            .Select(static file => file.Path)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "These how-tos name no ledger, so their refs print bare already. Write the ref without .Bare:\n  "
                + string.Join("\n  ", offenders)
        );
    }

    private static bool NamesLedger(string text) =>
        text.Contains("LedgerName", StringComparison.Ordinal) || text.Contains("AddLedger", StringComparison.Ordinal);
}
