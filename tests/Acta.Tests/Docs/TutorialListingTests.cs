using Xunit;

namespace Acta.Tests.Docs;

/// <summary>
/// The first-project tutorial's program builds at each stage the reader reaches, compiled as the reader's
/// <c>dotnet new web -n Reports</c> project with Acta's generators, so a listing that calls an API <c>src/</c> no longer
/// has fails here instead of in the reader's terminal.
/// </summary>
public sealed class TutorialListingTests
{
    private const string Tutorial = "site/learn/first-project.html";
    private const string FirstVersion = "first version";
    private const string FinalVersion = "final version";
    private const string JobLineVersion = "replace the [Job] line";

    [Fact]
    public void The_tutorial_shows_each_csharp_listing_once()
    {
        (string File, string Note)[] expected =
        [
            ("SalesFiles.cs", ""),
            ("SalesReportJobs.cs", FirstVersion),
            ("SalesReportJobs.cs", JobLineVersion),
            ("SalesReportJobs.cs", FinalVersion),
            ("Program.cs", FirstVersion),
            ("Program.cs", FinalVersion),
        ];

        var found = DocSampleExtraction
            .FileListings(DocSampleExtraction.Read(Tutorial))
            .Where(listing => listing.File.EndsWith(".cs", StringComparison.Ordinal))
            .Select(listing => (listing.File, listing.Note));

        Assert.Equal(expected.Order(), found.Order());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_tutorial_program_builds_at_each_stage(int stage)
    {
        var files = Stage(DocSampleExtraction.Read(Tutorial), stage);
        var errors = await ReaderProject.WebErrorsAsync("Reports", "Acta.Sqlite", files.Select(f => (f.File, f.Code)));

        Assert.True(
            errors.Count == 0,
            $"{Tutorial}, stage {stage} ({string.Join("; ", files.Select(f => f.Note.Length == 0 ? f.File : $"{f.File}, {f.Note}"))}) "
                + "does not build as the reader's project:\n  "
                + string.Join("\n  ", errors)
        );
    }

    /// <summary>
    /// The tutorial's C# files as the reader has them at a stage: 1 after the first program, 2 after the retry policy
    /// replaces the <c>[Job]</c> line, 3 after the final versions.
    /// </summary>
    private static (string File, string Note, string Code)[] Stage(string html, int stage)
    {
        var listings = DocSampleExtraction.FileListings(html);
        (string File, string Note, string Code) Listing(string file, string note) =>
            listings.Single(listing => listing.File == file && listing.Note == note);

        return stage switch
        {
            1 => [Listing("SalesFiles.cs", ""), Listing("SalesReportJobs.cs", FirstVersion), Listing("Program.cs", FirstVersion)],
            2 =>
            [
                Listing("SalesFiles.cs", ""),
                WithJobLine(Listing("SalesReportJobs.cs", FirstVersion), Listing("SalesReportJobs.cs", JobLineVersion).Code),
                Listing("Program.cs", FirstVersion),
            ],
            3 => [Listing("SalesFiles.cs", ""), Listing("SalesReportJobs.cs", FinalVersion), Listing("Program.cs", FinalVersion)],
            _ => throw new ArgumentOutOfRangeException(nameof(stage)),
        };
    }

    /// <summary>The listing with its one <c>[Job(...)]</c> line swapped for <paramref name="line"/>, as the reader is told to.</summary>
    private static (string File, string Note, string Code) WithJobLine((string File, string Note, string Code) listing, string line)
    {
        var lines = listing.Code.Split('\n');
        var index = Assert.Single(Enumerable.Range(0, lines.Length), i =>
            lines[i].TrimStart().StartsWith("[Job(", StringComparison.Ordinal)
        );
        lines[index] = line;
        return (listing.File, $"{listing.Note} with the [Job] line replaced", string.Join('\n', lines));
    }
}
