using Xunit;

namespace Acta.Tests.Docs;

/// <summary>
/// Drift gates over the code samples a newcomer meets first: the one-program-behind-every-door
/// invariant, the two copies of llms.txt, and the job-name rule.
/// </summary>
public sealed class DocSampleDriftTests
{
    [Theory]
    // Renderers take attributes after the language, and a fence written that way is still a sample.
    [InlineData("```csharp", true)]
    [InlineData("```csharp title=\"Program.cs\"", true)]
    [InlineData("```csharp {1,3-4}", true)]
    // Everything else is another language, or another language's prefix.
    [InlineData("```cs", false)]
    [InlineData("```csharp-interactive", false)]
    [InlineData("```bash", false)]
    [InlineData("```", false)]
    [InlineData("Program.cs```csharp", false)]
    public void A_fence_carries_a_sample_when_its_info_string_opens_with_the_language(string line, bool opens) =>
        Assert.Equal(opens, DocSampleExtraction.OpensCSharpFence(line));

    [Fact]
    public void The_first_run_program_is_byte_identical_in_every_door()
    {
        // No document is the designated truth: the doors are grouped by the program they publish, so a
        // drifting llms.txt reads as one group against three rather than as three drifting documents.
        var variants = DocSampleExtraction
            .FirstRunDocuments.GroupBy(DocSampleExtraction.FirstRunProgram, StringComparer.Ordinal)
            .Select(group => group.OrderBy(doc => doc, StringComparer.Ordinal).ToList())
            .OrderByDescending(group => group.Count)
            .ToList();

        Assert.True(
            variants.Count == 1,
            "The first-run program must be the same program in every door (line endings normalized), but the "
                + $"documents publish {variants.Count} different programs. Each line is one program's documents, "
                + "largest group first:\n  "
                + string.Join("\n  ", variants.Select(group => string.Join(", ", group)))
        );
    }

    [Fact]
    public void The_first_run_program_on_another_database_differs_only_where_it_names_the_database()
    {
        string[] provider = ["using Acta.", "j.Use", ".ConnectionString", ".MigrateOnStartup"];
        var shared = DocSampleExtraction
            .FirstRunPrograms("site/start.html")
            .Select(program => program.Split('\n').Where(line => !provider.Any(mark => line.Contains(mark, StringComparison.Ordinal))))
            .ToList();

        Assert.Equal(3, shared.Count);
        Assert.All(shared, program => Assert.Equal(shared[0], program));
    }

    [Fact]
    public void The_site_copy_of_llms_txt_matches_the_repository_root_copy()
    {
        // Raw bytes, not normalized text: the site copy is a copy, so a byte-order mark or a line-ending
        // change is drift too. This is the one comparison in the file that is literal.
        var root = File.ReadAllBytes(Path.Combine(DocSampleExtraction.RepoRoot, "llms.txt"));
        var site = File.ReadAllBytes(Path.Combine(DocSampleExtraction.RepoRoot, "site", "llms.txt"));

        Assert.True(
            root.AsSpan().SequenceEqual(site),
            $"site/llms.txt has drifted from the repository root llms.txt ({root.Length} bytes vs {site.Length}); "
                + "the published copy must be a byte-for-byte copy."
        );
    }

    [Fact]
    public void Every_job_name_in_a_sample_is_a_legal_user_job_name()
    {
        var failures = new List<string>();
        foreach (var document in DocSampleExtraction.FirstRunDocuments)
        {
            foreach (var block in DocSampleExtraction.CodeBlocks(document))
            {
                foreach (var name in DocSampleExtraction.JobNames(block))
                {
                    try
                    {
                        if (NameSyntax.Canonicalize(name, "jobName", NameSyntax.ExtendedMaxLength, reserveSystem: true) != name)
                        {
                            failures.Add($"{document}: [Job(\"{name}\")] is not lowercase, the form the generator requires.");
                        }
                    }
                    catch (ArgumentException ex)
                    {
                        failures.Add($"{document}: [Job(\"{name}\")] {ex.Message}");
                    }
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            "A documented sample declares a job name the runtime would reject at registration:\n  " + string.Join("\n  ", failures)
        );
    }

    [Fact]
    public void The_documented_samples_actually_declare_job_names()
    {
        // Guards the gate above against a silent pass: an extraction that stopped finding attributes
        // would validate an empty set and stay green forever.
        var names = DocSampleExtraction
            .FirstRunDocuments.SelectMany(DocSampleExtraction.CodeBlocks)
            .SelectMany(DocSampleExtraction.JobNames)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(["deliver-webhook", "fulfill-order", "ship-order"], names);
    }
}
