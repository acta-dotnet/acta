using Xunit;

namespace Acta.Tests.Docs;

/// <summary>
/// The programs a newcomer pastes from the first pages build, each in the project its page has the reader create.
/// </summary>
public sealed class PastedProgramTests
{
    private const string FirstJobGuide = "docs/first-job.md";

    [Theory]
    // site/llms.txt and site/start.html publish the README's SQLite program, held identical by DocSampleDriftTests.
    [InlineData("README.md", "Acta.Sqlite")]
    [InlineData("site/start.html", "Acta.Postgres")]
    [InlineData("site/start.html", "Acta.SqlServer")]
    public async Task The_first_run_program_builds_on_each_database(string document, string provider)
    {
        var program = Assert.Single(DocSampleExtraction.FirstRunPrograms(document), block =>
            block.Contains($"using {provider};", StringComparison.Ordinal)
        );

        AssertBuilt(
            $"{document}'s first-run program on {provider}",
            await ReaderProject.WebErrorsAsync("Shipping", provider, [("Program.cs", program)])
        );
    }

    [Fact]
    public async Task The_first_job_guides_console_program_builds_with_the_guides_other_files()
    {
        var blocks = DocSampleExtraction.CodeBlocks(FirstJobGuide);
        (string File, string Code) Block(string file, string opening) =>
            (file, Assert.Single(blocks, block => block.StartsWith(opening, StringComparison.Ordinal)));

        AssertBuilt(
            $"{FirstJobGuide}'s console program",
            await ReaderProject.ConsoleErrorsAsync(
                "Shipping",
                "Acta.Sqlite",
                [
                    Block("Jobs.cs", "// File: Jobs.cs\n"),
                    Block("Carrier.cs", "// File: Carrier.cs\n"),
                    Block("LabelPrinter.cs", "// File: LabelPrinter.cs\n"),
                    // The guide's one block with no file line: the console program that replaces the web one.
                    Block("Program.cs", "using "),
                ]
            )
        );
    }

    private static void AssertBuilt(string program, IReadOnlyList<string> errors) =>
        Assert.True(errors.Count == 0, $"{program} does not build as the reader's project:\n  {string.Join("\n  ", errors)}");
}
