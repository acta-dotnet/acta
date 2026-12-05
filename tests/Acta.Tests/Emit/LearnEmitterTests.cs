using Acta.Emit.Features.Learn;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Emit;

// The how-tos are written from their programs. These drive the emitter against a throwaway root that holds one
// how-to, so each rule of the markup is a fact of its own; the last test holds the real repository to its own pages.
public sealed class LearnEmitterTests : IDisposable
{
    private const string HowTo = "learn/000-basics/001-first";
    private const string Page = "site/learn/001-first.html";

    private static readonly string Program = Normalized(
        """
        // How to greet someone
        // One line says what the program shows.
        using Acta;

        var jobs = host.Services.GetRequiredService<IJobs>();

        // learn: Enqueue the greeting
        // The call writes the job as a row.
        await jobs.EnqueueAsync(new Greet("Ada"));

        // learn: end
        Console.WriteLine("enqueued");
        """
    );

    private const string Readme = "# How to greet someone\n\n## Remember\n\n- The job is a row before anything runs it.\n";

    private const string SearchWords = """{ "001-first": "say hello" }""";

    private static readonly string Sections = Normalized(
        $$"""
        {
          "sections": [{ "key": "start", "title": "Start jobs", "blurb": "Ways to start work.", "howTos": ["001-first"] }],
          "tour": ["001-first"],
          "lookAlikes": [],
          "searchWords": {{SearchWords}}
        }
        """
    );

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"acta-learn-{Guid.NewGuid():N}");

    public LearnEmitterTests()
    {
        Write($"{HowTo}/first.cs", Program);
        Write($"{HowTo}/README.md", Readme);
        Write("learn/runs.json", """{ "001-first": ["enqueued"] }""");
        Write(LearnLibrary.SectionsFile, Sections);
        Write(
            LearnApi.SurfaceFile,
            """
            # A made-up public surface
            interface Acta.IJobs
                System.Threading.Tasks.Task<Acta.JobRef> EnqueueAsync(System.Object input)
                System.Threading.Tasks.Task CancelAsync(Acta.JobRef job)
            readonly record struct Acta.JobRef
                System.String Name { get; }
                System.TimeSpan TimeUntilDeadline { get; }
            sealed class Acta.Redis.RedisWakeupOptions
                static readonly System.TimeSpan MaxRemoteWakeJitter
            static class Acta.JobStatusCodeExtensions
                static System.Boolean get_IsFinished(Acta.JobStatusCode status)
            """
        );
        Write(
            LearnPages.Tutorial,
            """
            <style>
              /* Self-hosted fonts */
            </style>
              <a class="skip-link" href="#content">Skip</a>
              <main id="content">
                <footer class="site-footer">
                </footer>
              </main>
            """
        );
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_marked_step_is_a_step_of_the_page_with_its_lines_emphasised()
    {
        var emitted = LearnEmitter.Emit(_root);

        var page = emitted[Page];
        Assert.Contains("<h1>How to greet someone</h1>", page, StringComparison.Ordinal);
        Assert.Contains("<span class=\"step-n\">1</span>Enqueue the greeting</h2>", page, StringComparison.Ordinal);
        Assert.Contains("<p>The call writes the job as a row.</p>", page, StringComparison.Ordinal);
        Assert.Contains("<span class=\"hl\"><span class=\"k\">await</span> jobs.EnqueueAsync(", page, StringComparison.Ordinal);

        var twin = emitted["site/learn/001-first.md"];
        Assert.Contains("## 1. Enqueue the greeting", twin, StringComparison.Ordinal);
        Assert.Contains("Its output must contain:\n\n```text\nenqueued\n```", twin, StringComparison.Ordinal);
        Assert.Contains("https://useacta.net/learn/001-first</loc>", emitted["site/learn/sitemap.xml"], StringComparison.Ordinal);
        Assert.Contains(
            "| 001 | [first](../../learn/000-basics/001-first/) |",
            emitted["docs/reference/how-tos.md"],
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void A_link_in_a_summary_leads_from_the_table_of_how_tos_where_it_leads_from_the_program()
    {
        Write(
            $"{HowTo}/first.cs",
            Program.Replace(
                "// One line says what the program shows.",
                "// One line says what [the guide](../../../docs/guide.md) shows.",
                StringComparison.Ordinal
            )
        );

        var table = LearnEmitter.Emit(_root)["docs/reference/how-tos.md"];

        Assert.Contains("| One line says what [the guide](../../docs/guide.md) shows |", table, StringComparison.Ordinal);
    }

    [Fact]
    public void A_page_ends_with_a_link_to_its_program_on_main_and_embeds_no_whole_program()
    {
        Write($"{HowTo}/Other.cs", "public sealed class OnlyInTheSecondFile;");

        var emitted = LearnEmitter.Emit(_root);

        const string Folder = "https://github.com/acta-dotnet/acta/tree/main/learn/000-basics/001-first";
        Assert.Contains(
            $"<div class=\"step source-link\"><p><a href=\"{Folder}\">View complete source on GitHub</a></p>\n<p>Verified with every Acta release</p></div>",
            emitted[Page],
            StringComparison.Ordinal
        );
        Assert.Contains(
            $"[View complete source on GitHub]({Folder})\n\nVerified with every Acta release\n",
            emitted["site/learn/001-first.md"],
            StringComparison.Ordinal
        );
        Assert.DoesNotContain(emitted, pair => pair.Key.EndsWith(".program.md", StringComparison.Ordinal));
        Assert.DoesNotContain(emitted, pair => pair.Value.Contains("OnlyInTheSecondFile", StringComparison.Ordinal));
        Assert.DoesNotContain("The whole program", emitted[Page], StringComparison.Ordinal);
    }

    [Fact]
    public void A_program_of_one_file_is_linked_by_its_file()
    {
        var page = LearnEmitter.Emit(_root)[Page];

        Assert.Contains(
            "href=\"https://github.com/acta-dotnet/acta/blob/main/learn/000-basics/001-first/first.cs\">View complete source on GitHub</a>",
            page,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void A_program_that_calls_a_repository_helper_says_so_beside_the_source_link_on_the_page_and_in_the_twin()
    {
        Write(
            $"{HowTo}/first.cs",
            Program.Replace("using Acta;", "using Acta;\nj.UseLocalDatabase(builder.Configuration);", StringComparison.Ordinal)
        );

        var emitted = LearnEmitter.Emit(_root);

        const string Note = "is a helper of the Acta repository, not of the packages: in your own app, register the database with";
        Assert.Contains(
            $"<p class=\"hint\"><code>UseLocalDatabase</code> {Note} <code>UseSqlite</code>",
            emitted[Page],
            StringComparison.Ordinal
        );
        Assert.Contains(
            $"Verified with every Acta release\n\n`UseLocalDatabase` {Note} `UseSqlite`",
            emitted["site/learn/001-first.md"],
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void The_notes_of_the_readme_are_on_the_page_and_in_the_twin_before_the_source_link()
    {
        Write($"{HowTo}/README.md", Readme + "\n## Why a row\n\nThe job is stored first.\n");

        var emitted = LearnEmitter.Emit(_root);

        Assert.Contains("<summary>Notes on the program</summary>", emitted[Page], StringComparison.Ordinal);
        Assert.Contains("<h3>Why a row</h3>", emitted[Page], StringComparison.Ordinal);
        var twin = emitted["site/learn/001-first.md"];
        Assert.Contains("## Notes on the program\n\n### Why a row\n\nThe job is stored first.\n", twin, StringComparison.Ordinal);
        Assert.True(
            twin.IndexOf("## Notes on the program", StringComparison.Ordinal)
                < twin.IndexOf("[View complete source", StringComparison.Ordinal)
        );
    }

    [Fact]
    public void The_one_set_of_pages_is_readable_as_it_is_served()
    {
        var emitted = LearnEmitter.Emit(_root);

        var page = emitted[Page];
        Assert.Contains("<section class=\"step\" id=\"step-1\"><h2>", page, StringComparison.Ordinal);
        Assert.Contains("<pre><code class=\"language-csharp\">", page, StringComparison.Ordinal);
        Assert.Contains("<pre><code class=\"language-bash\">", page, StringComparison.Ordinal);
        Assert.Contains("aria-label=\"Copy first.cs\">Copy</button>", page, StringComparison.Ordinal);
        foreach (var text in new[] { page, emitted["site/learn.html"] })
        {
            Assert.DoesNotContain("data-reader", text, StringComparison.Ordinal);
            Assert.DoesNotContain("agent-face", text, StringComparison.Ordinal);
            Assert.DoesNotContain("id=\"agents\"", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_rule_and_a_question_in_the_readme_reach_the_page()
    {
        Write(
            $"{HowTo}/README.md",
            """
            # How to greet someone

            ## Remember

            - The job is a row before anything runs it.

            ## Check yourself

            **Where is the job after the enqueue?**

            - In memory
            - In a row

            <details><summary>Answer</summary>

            In a row. The enqueue stores it.

            </details>
            """
        );

        var page = LearnEmitter.Emit(_root)[Page];

        Assert.Contains("<li>The job is a row before anything runs it.</li>", page, StringComparison.Ordinal);
        Assert.Contains("<div class=\"check\" data-answer=\"1\">", page, StringComparison.Ordinal);
        Assert.Contains("<b>In a row.</b> The enqueue stores it.", page, StringComparison.Ordinal);
    }

    [Fact]
    public void A_step_left_open_stops_the_emit()
    {
        Write($"{HowTo}/first.cs", Program.Replace("// learn: end\n", "", StringComparison.Ordinal));

        var stop = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains("the step \"Enqueue the greeting\" is never closed", stop.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_program_that_marks_no_step_stops_the_emit()
    {
        Write($"{HowTo}/first.cs", "// How to greet someone\n// One line.\nConsole.WriteLine(\"enqueued\");\n");

        var stop = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains("no \"// learn:\" step", stop.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_program_that_names_no_task_stops_the_emit()
    {
        Write($"{HowTo}/first.cs", Program.Replace("// How to greet someone\n", "", StringComparison.Ordinal));

        var stop = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains("no file opens with a \"// How to\" comment", stop.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_how_to_in_no_section_stops_the_emit()
    {
        Write("learn/000-basics/002-second/second.cs", Program);
        Write("learn/000-basics/002-second/README.md", Readme);
        Write("learn/runs.json", """{ "001-first": ["enqueued"], "002-second": ["enqueued"] }""");

        var stop = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains("learn/000-basics/002-second is in no section", stop.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("# How to greet someone\n\n## Why a row\n\nThe job is stored first.\n")]
    public void A_how_to_with_no_remember_list_stops_the_emit(string? readme)
    {
        if (readme is null)
        {
            File.Delete(LearnLibrary.PathOf(_root, $"{HowTo}/README.md"));
        }
        else
        {
            Write($"{HowTo}/README.md", readme);
        }

        var stop = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains("learn/000-basics/001-first: no \"## Remember\" list in README.md", stop.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Job(\"greet\", MaxAttempts = 3, Mood = \"cheerful\")]")]
    [InlineData("[Obsolete, Acta.JobAttribute(\"greet\", Mood = \"cheerful\")]")]
    public void A_setting_a_step_shows_with_no_card_stops_the_emit(string attribute)
    {
        Write($"{HowTo}/first.cs", Greeting(attribute));

        var stop = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains("learn/000-basics/001-first shows the setting Mood, which has no card", stop.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("// [Job(\"greet\", Mood = \"cheerful\")]\n    [Job(\"greet\")]")]
    [InlineData("[Route(\"greet\", Mood = \"cheerful\")]\n    [Job(\"greet\")]")]
    public void A_setting_in_a_comment_or_on_another_attribute_does_not_stop_the_emit(string lines)
    {
        Write($"{HowTo}/first.cs", Greeting(lines));

        LearnEmitter.Emit(_root);
    }

    private static string Greeting(string attribute) =>
        $$"""
            // How to greet someone
            // One line says what the program shows.
            public sealed class Jobs
            {
                // learn: Greet cheerfully
                {{attribute}}
                public void Greet(Greet input) => Console.WriteLine("enqueued");
                // learn: end
            }
            """;

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "001-first": " " }""")]
    public void A_how_to_with_no_search_words_or_blank_ones_stops_the_emit(string searchWords)
    {
        Write(LearnLibrary.SectionsFile, Sections.Replace(SearchWords, searchWords, StringComparison.Ordinal));

        var stop = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains(
            "learn/000-basics/001-first has no search words: add them under \"searchWords\" in learn/sections.json",
            stop.Message,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void The_hub_index_carries_the_search_words_the_folder_and_the_api_names_the_steps_use()
    {
        Write(
            $"{HowTo}/first.cs",
            """"
            // How to greet someone
            // One line says what the program shows.
            using Acta;

            var jobs = host.Services.GetRequiredService<IJobs>();

            // learn: Enqueue the greeting
            // The call writes the job as a row.
            var greeting = await jobs.EnqueueAsync(new Greet("Ada")); // not CancelAsync
            // CancelAsync would take it back.
            Console.WriteLine(greeting.Name + " is a JobRef");
            Console.WriteLine($"{greeting.TimeUntilDeadline} of {RedisWakeupOptions.MaxRemoteWakeJitter}"); /* CancelAsync */
            Console.WriteLine(greeting.Status.IsFinished);
            var help = """
                CancelAsync takes it back.
                """;

            // learn: end
            Console.WriteLine("enqueued");
            """"
        );

        var hub = LearnEmitter.Emit(_root)["site/learn.html"];

        // IJobs stands outside the step, CancelAsync only in comments and in the text of a string, JobRef only in a
        // string, and Name is one word. TimeUntilDeadline is code inside its string.
        Assert.Contains(
            "\"k\":\"say hello\",\"f\":\"first\",\"a\":\"EnqueueAsync IsFinished MaxRemoteWakeJitter RedisWakeupOptions TimeUntilDeadline\"",
            hub,
            StringComparison.Ordinal
        );
    }

    [Fact]
    public void A_step_in_a_long_type_shows_the_member_it_stands_on_and_no_long_neighbour()
    {
        var filler = string.Join('\n', Enumerable.Range(1, 20).Select(n => $"        Console.WriteLine({n});"));
        Write(
            $"{HowTo}/first.cs",
            $$"""
            // How to greet someone
            // One line says what the program shows.
            public sealed class Jobs
            {
                // learn: Give the job a retry budget
                [Job(
                    "greet",
                    MaxAttempts = 3
                )]
                // learn: end
                public void Greet(Greet input)
                {
                    Console.WriteLine("enqueued");
                }

                [Job("other")]
                public void Other(Other input)
                {
            {{filler}}
                }
            }
            """
        );

        var twin = LearnEmitter.Emit(_root)["site/learn/001-first.md"];

        Assert.Contains("    MaxAttempts = 3\n)]\npublic void Greet(Greet input)\n{", twin, StringComparison.Ordinal);
        Assert.DoesNotContain("public void Other", twin, StringComparison.Ordinal);
        Assert.DoesNotContain("public sealed class Jobs", twin, StringComparison.Ordinal);
    }

    [Fact]
    public void A_page_no_program_stands_behind_is_a_stray()
    {
        Write("site/learn/009-gone.html", "<html></html>");

        var strays = LearnEmitter.Strays(_root, LearnEmitter.Emit(_root));

        Assert.Equal(["site/learn/009-gone.html"], strays);
    }

    [Fact]
    public void An_old_address_in_the_sections_file_sends_a_browser_to_the_how_to()
    {
        Write(
            LearnLibrary.SectionsFile,
            """
            {
              "sections": [{ "key": "start", "title": "Start jobs", "blurb": "Ways to start work.", "howTos": ["001-first"] }],
              "tour": ["001-first"],
              "lookAlikes": [],
              "searchWords": { "001-first": "say hello" },
              "redirects": { "001-greeting": "001-first" }
            }
            """
        );

        var emitted = LearnEmitter.Emit(_root);

        var redirect = emitted["site/learn/001-greeting.html"];
        Assert.Contains("<meta http-equiv=\"refresh\" content=\"0; url=/learn/001-first\" />", redirect, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"canonical\" href=\"https://useacta.net/learn/001-first\" />", redirect, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", redirect, StringComparison.Ordinal);
        Assert.Contains("(/learn/001-first.md)", emitted["site/learn/001-greeting.md"], StringComparison.Ordinal);
        Assert.DoesNotContain("001-greeting", emitted["site/learn/sitemap.xml"], StringComparison.Ordinal);
    }

    [Fact]
    public void The_repositorys_how_tos_are_the_ones_its_programs_emit()
    {
        var root = IntegrationConfig.FindRepoRoot();

        var emitted = LearnEmitter.Emit(root);

        Assert.NotEmpty(emitted);
        var stale = LearnEmitter.Stale(root, emitted).Concat(LearnEmitter.Strays(root, emitted)).ToList();
        Assert.True(
            stale.Count == 0,
            "The how-tos no longer match their programs. Regenerate them: dotnet run --project tools/Acta.Emit -- docs\n  "
                + string.Join("\n  ", stale.Take(12))
        );
    }

    private static string Normalized(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private void Write(string relative, string text)
    {
        var path = LearnLibrary.PathOf(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Normalized(text));
    }
}
