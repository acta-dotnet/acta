using System.Text.RegularExpressions;
using Acta.Tests.Architecture;
using Xunit;

namespace Acta.Tests.Schema;

/// <summary>
/// SQLite stores an instant as epoch milliseconds, and an operator view shows it as the ISO 8601 text the other
/// providers' views read as. A bare instant column in a view's select list would show the stored number.
/// </summary>
public sealed partial class SqliteViewInstantTests
{
    [Fact(DisplayName = "A SQLite operator view shows every instant as ISO 8601 text, never the stored number")]
    public void No_sqlite_view_selects_a_bare_instant()
    {
        var views = ShippedCode.SourceFiles("*View.sqlite.sql").ToList();

        // The scan must be reading the views, or a moved folder would pass unseen.
        Assert.Contains(views, view => File.ReadAllText(view.Path).Contains("strftime(", StringComparison.Ordinal));
        Assert.Empty(
            views.SelectMany(view =>
                File.ReadLines(view.Path).Where(line => BareInstant().IsMatch(line)).Select(line => $"{view.Relative}: {line.Trim()}")
            )
        );
    }

    [GeneratedRegex(@"^\s+\w+\.\w+_utc,?\s*$")]
    private static partial Regex BareInstant();
}
