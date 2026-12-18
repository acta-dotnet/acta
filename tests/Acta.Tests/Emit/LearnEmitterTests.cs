using System.IO.Compression;
using Acta.Emit.Features.Learn;
using Acta.Emit.Features.Site;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Emit;

// The how-tos and tutorials are written from their programs. These drive the emitter against a throwaway root that
// holds one how-to, and one tutorial where a fact is about tutorials, so each rule of the markup is a fact of its own;
// the last test holds the real repository to its own programs.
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

    private const string Tutorial = "learn/tutorials/party";

    private static readonly string TutorialText = Normalized(
        """
        # Throw a party

        Start one job and see it run.

        About 5 minutes · .NET 10

        <!-- learn: Party.cs -->

        ## Build it

        The call that starts it:

        <!-- learn: Enqueue the party -->

        <!-- learn: Program.cs, folded -->

        ## Run it

        ```bash
        dotnet run
        ```

        ```output
        [run 7] party started
        ```

        The run as a drawing:

        <!-- learn: run.svg -->

        > ### Read the rows
        >
        > Open the database and read its steps.
        >
        > ```sql
        > SELECT step_name,
        >        step_status
        > FROM acta_steps_view;
        > ```

        Next, [the first how-to](../../000-basics/001-first/).
        """
    );

    private static readonly string PartyFile = Normalized(
        """
        public sealed record Party(string Name);

        public sealed class Host
        {
            public async Task Throw(Party party, JobContext ctx)
            {
                // ctx.RunStepAsync( in a comment is no call.
                await ctx.RunStepAsync("cake", step =>
                    Bake(party)
                );
                Console.WriteLine(ctx.JobId);
            }
        }
        """
    );

    private const string Drawing =
        """<svg xmlns="http://www.w3.org/2000/svg" class="dg dg-run" viewBox="0 0 10 10" role="img" aria-label="One job and the worker that ran it."><rect class="dg-worker" width="4" height="4"/></svg>""";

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
            sealed class Acta.Remote.RemoteWakeOptions
                static readonly System.TimeSpan MaxRemoteWakeJitter
            static class Acta.JobStatusExtensions
                static System.Boolean get_IsFinished(Acta.JobStatus status)
            """
        );
        Write(
            LearnPages.FirstProject,
            """
            <main id="content">
              <h1>Build a report service.</h1>
              <p class="lede">A service that finishes its reports.</p>
              <p class="byline">About an hour · .NET 10</p>
            </main>
            """
        );
        Write(
            LearnPages.Frame,
            """
              <a class="skip-link" href="#content">Skip</a>
              <header class="chrome">
                <a href="/learn">Learn</a>
                <a href="/start" aria-current="page">Get started</a>
              </header>
              <main id="content">
              </main>
              <footer class="site-footer">
              </footer>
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
        Assert.Contains(
            "<span class=\"hl\"><span class=\"k\">await</span> jobs.<span class=\"f\">EnqueueAsync</span>(",
            page,
            StringComparison.Ordinal
        );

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
    public void The_header_marks_the_index_as_the_open_page_and_learn_as_the_part_a_how_to_is_in()
    {
        var emitted = LearnEmitter.Emit(_root);

        Assert.Contains("<a href=\"/learn\" aria-current=\"page\">Learn</a>", emitted["site/learn.html"], StringComparison.Ordinal);
        Assert.Contains("<a href=\"/learn\" aria-current=\"true\">Learn</a>", emitted[Page], StringComparison.Ordinal);
        Assert.All([emitted["site/learn.html"], emitted[Page]], page =>
            Assert.Contains("<a href=\"/start\">Get started</a>", page, StringComparison.Ordinal)
        );
    }

    [Fact]
    public void A_section_of_the_index_folds_under_its_name_its_count_and_what_it_holds()
    {
        var hub = LearnEmitter.Emit(_root)["site/learn.html"];

        Assert.Contains("<details class=\"topic\" id=\"s-start\" data-section=\"start\">", hub, StringComparison.Ordinal);
        Assert.Contains(
            "<h3>Start jobs</h3><span class=\"topic-done\" data-progress></span><span class=\"topic-count\">1 how-to</span><span class=\"topic-say\">Ways to start work.</span>",
            hub,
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
            Console.WriteLine($"{greeting.TimeUntilDeadline} of {RemoteWakeOptions.MaxRemoteWakeJitter}"); /* CancelAsync */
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
            "\"k\":\"say hello\",\"f\":\"first\",\"a\":\"EnqueueAsync IsFinished MaxRemoteWakeJitter RemoteWakeOptions TimeUntilDeadline\"",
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
    public void A_tutorial_is_a_long_page_of_its_files_and_steps_listed_on_the_hub_the_index_and_the_sitemap()
    {
        WriteTutorial();

        var emitted = LearnEmitter.Emit(_root);

        var page = emitted["site/learn/party.html"];
        Assert.Contains("<h1>Throw a party</h1>", page, StringComparison.Ordinal);
        Assert.Contains("<p class=\"byline\">About 5 minutes · .NET 10</p>", page, StringComparison.Ordinal);
        Assert.Contains(
            "<li><a href=\"#build-it\">Build it</a></li><li><a href=\"#run-it\">Run it</a></li>",
            page,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "<section id=\"run-it\" aria-labelledby=\"run-it-title\">\n<h2 id=\"run-it-title\"><span class=\"step-n\">2</span>Run it</h2>",
            page,
            StringComparison.Ordinal
        );
        Assert.Contains("<details class=\"fold\"><summary><b>Program.cs</b><span>", page, StringComparison.Ordinal);
        Assert.True(
            page.IndexOf("<span class=\"file\">Party.cs</span>", StringComparison.Ordinal)
                < page.IndexOf("<nav class=\"contents\"", StringComparison.Ordinal),
            "what a tutorial opens with stands above the list of its parts"
        );
        Assert.Equal(3, page.Split("<span class=\"hl\">").Length - 1);
        Assert.Matches(
            "<p class=\"under-code\"><a href=\"[^\"]+/learn/tutorials/party\">View complete source on GitHub</a><span>Verified with every Acta release</span></p>\n"
                + "<p class=\"ct-legend\">The highlighted lines are where this code calls Acta\\. Point at anything with a dotted underline, or tap it, to see what it means\\.</p>\n"
                + " *<nav class=\"contents\"",
            page
        );
        Assert.Contains(
            "<aside class=\"callout\">\n<h3>Read the rows</h3>\n<p>Open the database and read its steps.</p>\n",
            page,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "<span class=\"k\">SELECT</span> step_name,\n       step_status\n<span class=\"k\">FROM</span> acta_steps_view;",
            page,
            StringComparison.Ordinal
        );
        Assert.Contains("<figcaption><span class=\"file\">Party.cs</span><button", page, StringComparison.Ordinal);
        Assert.Contains("<span class=\"file\">Program.cs</span><span class=\"note\">excerpt</span>", page, StringComparison.Ordinal);
        Assert.Contains("The comment under the mark is shown.", page, StringComparison.Ordinal);
        Assert.DoesNotContain("learn: ", page, StringComparison.Ordinal);
        Assert.Contains("<figure class=\"listing output\"><figcaption><span class=\"note\">Output</span>", page, StringComparison.Ordinal);
        Assert.Contains("<a href=\"/learn/001-first\">the first how-to</a>", page, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/assets/diagrams.css\" />", page, StringComparison.Ordinal);
        Assert.DoesNotContain("diagrams.css", emitted[Page], StringComparison.Ordinal);
        Assert.Contains($"<p>The run as a drawing:</p>\n<figure class=\"drawing\">{Drawing}</figure>", page, StringComparison.Ordinal);

        var hub = emitted["site/learn.html"];
        Assert.Contains(
            "<li><a href=\"/learn/party\">Throw a party</a><span>about 5 minutes</span></li><li><a href=\"/learn/first-project\">Build a report service</a><span>about an hour</span></li>",
            hub,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "{\"u\":\"/learn/party\",\"t\":\"Throw a party\",\"s\":\"Tutorial\",\"k\":\"celebrate\"",
            hub,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "{\"u\":\"/learn/first-project\",\"t\":\"Build a report service\",\"s\":\"Tutorial\"",
            hub,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "- [Throw a party](/learn/party.md), about 5 minutes: Start one job and see it run.",
            emitted["site/learn/index.md"],
            StringComparison.Ordinal
        );
        Assert.Contains("https://useacta.net/learn/party</loc>", emitted["site/learn/sitemap.xml"], StringComparison.Ordinal);
        var twin = emitted["site/learn/party.md"];
        Assert.Contains(
            $"About 5 minutes · .NET 10\n\n`Party.cs`:\n\n```csharp\n{PartyFile}\n```\n\n## Build it",
            twin,
            StringComparison.Ordinal
        );
        Assert.Contains("> ### Read the rows\n>\n> Open the database and read its steps.", twin, StringComparison.Ordinal);
        Assert.Contains("`Program.cs` (excerpt):\n\n```csharp\n// The comment under the mark is shown.\n", twin, StringComparison.Ordinal);
        Assert.Contains("[the first how-to](/learn/001-first.md)", twin, StringComparison.Ordinal);
        Assert.Contains("The run as a drawing:\n\nDrawing: One job and the worker that ran it.\n\n", twin, StringComparison.Ordinal);
    }

    [Fact]
    public void A_shared_link_to_a_tutorial_shows_the_tutorials_own_card_where_it_has_one_and_the_sites_card_where_not()
    {
        WriteTutorial();

        var shared = LearnEmitter.Emit(_root)["site/learn/party.html"];
        Write($"{LearnLibrary.Cards}/party.png", "a picture");
        var own = LearnEmitter.Emit(_root)["site/learn/party.html"];

        Assert.Contains(
            "<meta property=\"og:image\" content=\"https://useacta.net/assets/social-card.png\" />",
            shared,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "<meta property=\"og:image\" content=\"https://useacta.net/assets/cards/party.png\" />",
            own,
            StringComparison.Ordinal
        );
        Assert.Contains("<meta property=\"og:image:alt\" content=\"Throw a party\" />", own, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        Tutorial + "/TUTORIAL.md",
        "<!-- learn: Enqueue the party -->",
        "<!-- learn: Enqueue the cake -->",
        "shows \"Enqueue the cake\", which is neither a file of the program nor a \"// learn:\" step in it, nor a drawing beside it"
    )]
    [InlineData(Tutorial + "/TUTORIAL.md", "<!-- learn: Program.cs, folded -->", "", "shows Program.cs whole nowhere")]
    [InlineData(Tutorial + "/TUTORIAL.md", "<!-- learn: run.svg -->", "", "does not show run.svg exactly once")]
    [InlineData(
        Tutorial + "/run.svg",
        "<rect",
        "<style>rect { fill: red; }</style><rect",
        "learn/tutorials/party/run.svg is not a drawing a page can hold"
    )]
    [InlineData(
        Tutorial + "/run.svg",
        " viewBox=",
        " width=\"10\" viewBox=",
        "learn/tutorials/party/run.svg is not a drawing a page can hold"
    )]
    [InlineData(
        Tutorial + "/Party.cs",
        "        await ctx.RunStepAsync(\"cake\", step =>",
        "        // learn: The cake\n        await ctx.RunStepAsync(\"cake\", step =>\n        // learn: end",
        "a call whose brackets never close in the lines shown with it"
    )]
    [InlineData(Tutorial + "/TUTORIAL.md", "[run 7] party started", "[run 7] cake eaten", "shows the output line \"[run 7] cake eaten\"")]
    [InlineData("learn/runs.json", "[\"party started\"]", "[\"party started\", \"party over\"]", "awaits \"party over\" from party")]
    [InlineData(Tutorial + "/Program.cs", "using Acta;", "using Acta;\nbuilder.UseLocalDatabase();", "calls LocalDatabase")]
    [InlineData(LearnLibrary.SectionsFile, "\"tutorials\": { \"party\": \"celebrate\" },", "", "learn/tutorials/party is not listed")]
    public void A_tutorial_whose_page_and_program_disagree_stops_the_emit(string file, string from, string to, string stop)
    {
        WriteTutorial();
        var text = File.ReadAllText(LearnLibrary.PathOf(_root, file));
        Assert.Contains(from, text, StringComparison.Ordinal);
        Write(file, text.Replace(from, to, StringComparison.Ordinal));

        var thrown = Assert.Throws<LearnException>(() => LearnEmitter.Emit(_root));

        Assert.Contains(stop, thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_site_bundle_holds_the_site_at_its_root_with_the_emitted_pages()
    {
        Write("site/_headers", "/learn/*.md\n");

        Assert.Equal(0, SiteCommand.Pack(_root));

        using var bundle = ZipFile.OpenRead(LearnLibrary.PathOf(_root, SiteCommand.Bundle));
        var entries = bundle.Entries.Select(entry => entry.FullName).ToList();
        Assert.Contains("_headers", entries);
        Assert.Contains("learn.html", entries);
        Assert.Contains("learn/001-first.html", entries);
        Assert.Contains("learn/001-first.md", entries);
        Assert.DoesNotContain(entries, entry => entry.StartsWith("site/", StringComparison.Ordinal));
    }

    [Fact]
    public void The_repositorys_how_tos_emit_and_their_table_is_the_one_emitted()
    {
        var root = IntegrationConfig.FindRepoRoot();

        var emitted = LearnEmitter.Emit(root);

        Assert.NotEmpty(emitted);
        var stale = LearnEmitter.Stale(root, LearnEmitter.Committed(emitted));
        Assert.True(
            stale.Count == 0,
            "The table of how-tos no longer matches the programs. Regenerate it: dotnet run --project tools/Acta.Emit -- docs\n  "
                + string.Join("\n  ", stale)
        );
    }

    /// <summary>A tutorial named party beside the how-to, listed in the sections file and awaited in the run list.</summary>
    private void WriteTutorial()
    {
        Write(
            $"{Tutorial}/Program.cs",
            """
            using Acta;

            // learn: Enqueue the party
            // The comment under the mark is shown.
            await jobs.EnqueueAsync(new Party("Ada"));

            // learn: end
            Console.WriteLine("party started");
            """
        );
        Write($"{Tutorial}/Party.cs", PartyFile);
        Write($"{Tutorial}/TUTORIAL.md", TutorialText);
        Write($"{Tutorial}/run.svg", Drawing);
        Write("learn/runs.json", """{ "001-first": ["enqueued"], "party": ["party started"] }""");
        Write(
            LearnLibrary.SectionsFile,
            Sections.Replace("\"tour\":", "\"tutorials\": { \"party\": \"celebrate\" },\n  \"tour\":", StringComparison.Ordinal)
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
