using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using static Acta.Emit.Features.Learn.ListingColour;

namespace Acta.Emit.Features.Learn;

/// <summary>
/// Writes the pages of the Learn section. The header, the footer and the font preloads come from Get started,
/// <c>site/start.html</c>, which is kept by hand: a change to the site's navigation there reaches every how-to and
/// tutorial on the next run.
/// </summary>
internal sealed partial class LearnPages
{
    public const string FirstProject = "site/learn/first-project.html";
    public const string Frame = "site/start.html";
    private const string Origin = "https://useacta.net";
    private const string Repository = LearnText.Repository;

    private static readonly string AboutActa =
        $"{{\"@type\":\"SoftwareSourceCode\",\"name\":\"Acta\",\"programmingLanguage\":\"C#\",\"codeRepository\":{Json(Repository)}}}";

    private readonly LearnLibrary _library;
    private readonly LearnText _text;
    private readonly string _preloads;
    private readonly string _chrome;
    private readonly string _footer;

    /// <summary>The first project as the Learn page lists it, read from its own header. It has no Markdown twin.</summary>
    private readonly (string Title, string Url, string Twin, string Time, string Lede) _firstProject;

    public LearnPages(LearnLibrary library, string repoRoot)
    {
        _library = library;
        _text = new LearnText(library);
        var frame = LearnLibrary.Read(repoRoot, Frame);
        _preloads = string.Join("\n  ", Preload().Matches(frame).Select(m => m.Value));
        _chrome = Between(frame, "  <a class=\"skip-link\"", "  <main id=\"content\">", "header")
            .Replace(" aria-current=\"page\"", "", StringComparison.Ordinal);
        _footer = Between(frame, "  <footer class=\"site-footer\">", "  </footer>", "footer") + "  </footer>";
        var head = FirstProjectHead().Match(LearnLibrary.Read(repoRoot, FirstProject));
        if (!head.Success)
        {
            throw new LearnException($"{FirstProject} no longer has its title, lede and byline");
        }
        string Text(int group) => WebUtility.HtmlDecode(head.Groups[group].Value);
        var url = $"/learn/{Path.GetFileNameWithoutExtension(FirstProject)}";
        _firstProject = (Text(1).TrimEnd('.'), url, url, Listed(Tutorial.TimeOf(Text(3))), Text(2));
    }

    private static string Between(string page, string from, string to, string what)
    {
        var start = page.IndexOf(from, StringComparison.Ordinal);
        var end = start < 0 ? -1 : page.IndexOf(to, start, StringComparison.Ordinal);
        return start >= 0 && end >= 0 ? page[start..end] : throw new LearnException($"{Frame} no longer has its {what}");
    }

    /// <summary>
    /// The tutorials in the order of the sections file, then the hand-kept first project, each with the address a Markdown
    /// reader follows and its time as a list shows it, "about an hour"; the titles and the ledes are plain text.
    /// </summary>
    private IEnumerable<(string Title, string Url, string Twin, string Time, string Lede)> Tutorials() =>
        _library
            .Tutorials.Select(tutorial =>
                (LearnText.Plain(tutorial.Title), tutorial.Url, tutorial.Url + ".md", Listed(tutorial.Time), LearnText.Plain(tutorial.Lede))
            )
            .Append(_firstProject);

    private static string Listed(string time) => char.ToLowerInvariant(time[0]) + time[1..];

    // ---- shared page pieces ----

    private string Page(
        string title,
        string description,
        string url,
        string md,
        string body,
        IEnumerable<string> structuredData,
        bool search = false,
        (string Url, string Alt)? card = null
    )
    {
        // A page with no picture of its own shares the site's card.
        var (image, imageAlt) = card ?? ("/assets/social-card.png", "Acta: durable execution for .NET. Postgres, SQL Server, SQLite.");
        var structured = string.Concat(structuredData.Select(json => $"\n  <script type=\"application/ld+json\">{json}</script>"));
        var ranking = search ? "\n  <script src=\"/assets/learn-search.js\"></script>" : "";
        var drawings = body.Contains("class=\"dg ", StringComparison.Ordinal)
            ? "\n  <link rel=\"stylesheet\" href=\"/assets/diagrams.css\" />"
            : "";
        // The header marks the open page on the index, and the part of the site it is in on every other page.
        var current = url == "/learn" ? "page" : "true";
        var chrome = _chrome.Replace("<a href=\"/learn\">", $"<a href=\"/learn\" aria-current=\"{current}\">", StringComparison.Ordinal);
        return $"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <title>{Esc(title)}</title>
              <meta name="description" content="{Esc(description)}" />
              <link rel="canonical" href="{Origin}{url}" />
              <meta name="theme-color" content="#ffffff" />
              <meta property="og:type" content="article" />
              <meta property="og:site_name" content="Acta for .NET" />
              <meta property="og:title" content="{Esc(title)}" />
              <meta property="og:description" content="{Esc(description)}" />
              <meta property="og:url" content="{Origin}{url}" />
              <meta property="og:image" content="{Origin}{image}" />
              <meta property="og:image:width" content="1200" />
              <meta property="og:image:height" content="630" />
              <meta property="og:image:alt" content="{Esc(imageAlt)}" />
              <meta name="twitter:card" content="summary_large_image" />
              <meta name="twitter:creator" content="@markovoncina" />{structured}
              <link rel="icon" href="/favicon.svg" type="image/svg+xml" />
              <link rel="alternate" type="text/plain" href="/llms.txt" title="Acta for AI assistants" />
              <link rel="alternate" type="text/markdown" href="{md}" title="This page as Markdown" />
              {_preloads}
              <link rel="stylesheet" href="/assets/site.css" />
              <link rel="stylesheet" href="/assets/learn.css" />{drawings}
              <script src="/assets/theme.js"></script>
            </head>
            <body>
            {chrome}
              <main id="content">
            {body}
              </main>
            {_footer}
              <p class="sr-only" id="copy-status" aria-live="polite"></p>{ranking}
              <script src="/assets/learn.js"></script>
            </body>
            </html>

            """;
    }

    /// <summary>The program on GitHub: its file when it is one, its folder when it is several.</summary>
    private static string SourceUrl(HowTo entry) =>
        entry.Files is [var only] ? $"{Repository}/blob/main/{entry.Dir}/{only.Name}" : $"{Repository}/tree/main/{entry.Dir}";

    /// <summary>
    /// What a reader who copies an excerpt needs to know: a helper the program calls is the repository's, not the
    /// packages'. The page and its Markdown twin both say it in these words.
    /// </summary>
    private static string HelperNote(HowTo entry) =>
        $"{string.Join(" and ", entry.Helpers)} {(entry.Helpers.Count > 1 ? "are helpers" : "is a helper")} of the Acta repository, not of the packages: in your own app, register the database with `UseSqlite`, `UsePostgres` or `UseSqlServer`.";

    private const string LabNote =
        "This program is an Engineering Lab: beside the how-to it prints the rows that show what happened, and its notes weigh the design against the alternatives.";

    private static string NotesTitle(HowTo entry) =>
        entry.Lab ? LabPrefix().Replace(entry.Heading ?? "", "The lab behind it: ") : "Notes on the program";

    /// <summary>A listing whose emphasised lines carry a band.</summary>
    private static string RowsHtml(IReadOnlyList<ShownRow> rows) =>
        Banded(string.Join('\n', LearnText.Dedent(rows.Select(row => row.Source))), n => n < rows.Count && rows[n].Emphasised);

    /// <summary>Coloured C# in which each line <paramref name="emphasised"/> names carries the band.</summary>
    private static string Banded(string code, Func<int, bool> emphasised) =>
        string.Join(
            '\n',
            CSharpColour
                .Colour(code)
                .Split('\n')
                .Select((line, n) => emphasised(n) ? $"<span class=\"hl\">{(line.Length > 0 ? line : " ")}</span>" : line)
        );

    private const string HintLegend = "Point at anything with a dotted underline, or tap it, to see what it means.";

    /// <summary>Whether a listing in <paramref name="html"/> marks a name or a setting that a card explains.</summary>
    private static bool HasHints(string html) =>
        html.Contains("class=\"ct\"", StringComparison.Ordinal) || html.Contains("class=\"st\"", StringComparison.Ordinal);

    private static (string Key, string Label, string Text) StatusOf(HowTo entry) =>
        entry.Prints is not null
            ? (
                "checked",
                "Checked every release",
                "Before each release, Acta Verify runs this program and checks that its output contains these lines."
            )
        : entry.Skip is not null ? ("proven", "Proven by other suites", $"The release check does not run this program. {entry.Skip}")
        : ("checked", "Runs as a test", "This program is a test project: it passes or fails with the test suite.");

    private static string Marks(HowTo entry) => entry.Lab ? "<span class=\"mark\">Lab</span>" : "";

    // ---- one how-to: its page ----

    private List<(string Title, string Html)> Steps(HowTo entry)
    {
        var list = entry
            .Flow.Select(step =>
                (
                    step.Title,
                    (step.Prose.Length > 0 ? $"<p>{_text.Inline(step.Prose, entry.Dir)}</p>\n" : "")
                        + LearnText.Listing(step.File, step.Part ? "excerpt" : "", "csharp", RowsHtml(step.Rows))
                )
            )
            .ToList();
        var status = StatusOf(entry);
        var run =
            $"<p>From a clone of <a href=\"{Repository}\">the Acta repository</a>, with the .NET 10 SDK:</p>\n"
            + LearnText.Listing(null, "Terminal", "bash", Colour("bash", entry.Command));
        if (entry.Prints is not null)
        {
            run += LearnText.Listing(null, "Its output must contain", "text", Esc(string.Join('\n', entry.Prints)), output: true);
        }
        run += $"<p class=\"proof {status.Key}\"><b>{Esc(status.Label)}.</b> {Esc(status.Text)}</p>\n";
        list.Add((entry.Prints is not null ? "Run it and check the output" : "Run it", run));
        return list;
    }

    private string Article(HowTo entry)
    {
        var html = new StringBuilder();
        var steps = Steps(entry);
        for (var n = 0; n < steps.Count; n++)
        {
            html.Append(
                CultureInfo.InvariantCulture,
                $"<section class=\"step\" id=\"step-{n + 1}\"><h2><span class=\"step-n\">{n + 1}</span>{Esc(steps[n].Title)}</h2>\n{steps[n].Html}</section>\n"
            );
        }
        var rules = string.Concat(entry.Rules.Select(rule => $"<li>{_text.Inline(rule, entry.Dir)}</li>"));
        html.Append(
            CultureInfo.InvariantCulture,
            $"<section class=\"step plain-step\" id=\"remember\"><h2>Remember</h2><ul class=\"rules\">{rules}</ul></section>\n"
        );
        if (entry.Checks.Count > 0)
        {
            html.Append("<section class=\"step plain-step\" id=\"check-yourself\"><h2>Check yourself</h2>");
            foreach (var check in entry.Checks)
            {
                var options = string.Concat(
                    check.Options.Select(option => $"<li><button type=\"button\">{_text.Inline(option, entry.Dir)}</button></li>")
                );
                html.Append(
                    CultureInfo.InvariantCulture,
                    $"<div class=\"check\" data-answer=\"{check.Answer}\"><p class=\"check-q\">{_text.Inline(check.Question, entry.Dir)}</p><ol class=\"check-options\">{options}</ol><details class=\"check-why\"><summary>Show the answer</summary><p><b>{_text.Inline(check.Options[check.Answer], entry.Dir)}.</b> {_text.Inline(check.Why, entry.Dir)}</p></details></div>"
                );
            }
            html.Append("</section>\n");
        }

        // The notes stay on the page, folded, so the how-to above them stays short.
        if (entry.Notes.Length > 0)
        {
            var lab = entry.Lab ? $"<p>{LabNote}</p>\n" : "";
            html.Append(
                CultureInfo.InvariantCulture,
                $"<details class=\"step lab-notes\" id=\"notes\"><summary>{_text.Inline(NotesTitle(entry))}</summary>\n{lab}{_text.Blocks(entry.Notes, entry.Dir)}</details>\n"
            );
        }

        var helpers = entry.Helpers.Count > 0 ? $"\n<p class=\"hint\">{_text.Inline(HelperNote(entry))}</p>" : "";
        html.Append(
            CultureInfo.InvariantCulture,
            $"<div class=\"step source-link\"><p><a href=\"{SourceUrl(entry)}\">View complete source on GitHub</a></p>\n<p>Verified with every Acta release</p>{helpers}</div>\n"
        );
        if (entry.Onward is { } onward)
        {
            html.Append(
                CultureInfo.InvariantCulture,
                $"<section class=\"step plain-step\" id=\"next\"><h2>Where to go next</h2><ul class=\"next-links\"><li><a href=\"{onward.Url}\">{Esc(onward.Title)}</a><span>{Esc(onward.Section.Title)}</span></li></ul></section>\n"
            );
        }
        var face = html.ToString();
        return HasHints(face) ? $"<p class=\"ct-legend\">{HintLegend}</p>\n" + face : face;
    }

    public string HowToPage(HowTo entry)
    {
        var status = StatusOf(entry);
        var section = entry.Section;
        var rail = string.Join(
            "\n            ",
            section.Entries.Select(e =>
                $"<li{(e == entry ? " aria-current=\"page\"" : "")}><a href=\"{e.Url}\" data-id=\"{e.Id}\"><span class=\"rail-n\">{e.Step}</span>{Esc(e.ShortTitle)}</a></li>"
            )
        );
        var previous = entry.Before is { } before
            ? $"<a href=\"{before.Url}\" rel=\"prev\" aria-label=\"Previous: {Esc(before.ShortTitle)}\">Previous</a>"
            : "<span></span>";
        var next = entry.After is { } after
            ? $"<a href=\"{after.Url}\" rel=\"next\" aria-label=\"Next: {Esc(after.ShortTitle)}\">Next</a>"
            : "";
        var sectionName = Esc(section.Title.ToLowerInvariant());
        var body = $"""
                <header class="wrap page-head howto-head">
                  <div class="howto-top">
                    <p class="record"><a href="/learn">learn acta</a><span aria-hidden="true">/</span><a href="/learn#s-{section.Key}">{sectionName}</a></p>
                    <form class="howto-find" action="/learn" role="search">
                      <label for="find">How do I</label>
                      <input id="find" name="q" type="search" autocomplete="off" spellcheck="false" enterkeyhint="search" placeholder="find another how-to" />
                    </form>
                  </div>
                  <h1>{Esc(entry.Title)}</h1>
                  <p class="lede">{_text.Inline(entry.Summary + ".", entry.Dir)}</p>
                  <p class="howto-context">A how-to for Acta, durable execution for .NET. <a href="/start">New to Acta? Run your first durable job in five minutes.</a></p>
                  <div class="howto-meta">
                    <span class="status {status.Key}">{Esc(status.Label)}</span>{Marks(entry)}
                    <a class="program" href="{Repository}/tree/main/{entry.Dir}"><code>{Esc(entry.Dir)}</code></a>
                  </div>
                </header>
                <div class="wrap howto-body">
                  <article class="howto">
            {Article(entry)}      </article>
                  <nav class="howto-rail" aria-label="This section">
                    <p class="rail-head"><a href="/learn#s-{section.Key}">{Esc(section.Title)}</a></p>
                    <ol>
                        {rail}
                    </ol>
                    <button class="button done-toggle" type="button" data-done-toggle="{entry.Id}" aria-pressed="false">Mark as done</button>
                    <p class="rail-turn">{previous}{next}</p>
                  </nav>
                </div>
                <section class="wrap newcomer" aria-labelledby="newcomer-title">
                  <h2 id="newcomer-title">New to Acta?</h2>
                  <p class="lede">Acta is durable execution for .NET: workflows and jobs that survive restarts, as a library inside your application with its durable state in your SQL database.</p>
                  <div class="actions">
                    <a class="button primary" href="/start">Run your first durable job in five minutes</a>
                    <a class="button" href="/learn">See every how-to</a>
                    <a class="button" href="/features">Everything Acta does</a>
                  </div>
                </section>
            """;

        // What a search result shows: the task, then what Acta is, then what the page gives.
        var description = $"{entry.Title} with Acta, durable execution for .NET. {LearnText.Plain(entry.Summary)}.";
        string[] structuredData =
        [
            $"{{\"@context\":\"https://schema.org\",\"@type\":\"TechArticle\",\"headline\":{Json(entry.Title)},\"description\":{Json(description)},\"url\":{Json(Origin + entry.Url)},\"inLanguage\":\"en\",\"articleSection\":{Json(section.Title)},\"isPartOf\":{{\"@type\":\"CollectionPage\",\"name\":\"Learn Acta\",\"url\":{Json(Origin + "/learn")}}},\"about\":{AboutActa}}}",
            $"{{\"@context\":\"https://schema.org\",\"@type\":\"BreadcrumbList\",\"itemListElement\":[{{\"@type\":\"ListItem\",\"position\":1,\"name\":\"Learn Acta\",\"item\":{Json(Origin + "/learn")}}},{{\"@type\":\"ListItem\",\"position\":2,\"name\":{Json(section.Title)},\"item\":{Json($"{Origin}/learn#s-{section.Key}")}}},{{\"@type\":\"ListItem\",\"position\":3,\"name\":{Json(entry.Title)},\"item\":{Json(Origin + entry.Url)}}}]}}",
        ];
        return Page($"{entry.Title} · Acta, durable execution for .NET", description, entry.Url, entry.Url + ".md", body, structuredData);
    }

    /// <summary>
    /// The page at a renamed how-to's old address. It sends a browser on without a script, and its canonical link moves a
    /// search engine's listing to the new address.
    /// </summary>
    public static string Redirect(HowTo entry) =>
        $"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <title>{Esc(entry.Title)}</title>
              <meta http-equiv="refresh" content="0; url={entry.Url}" />
              <link rel="canonical" href="{Origin}{entry.Url}" />
            </head>
            <body>
              <p>This how-to is now at <a href="{entry.Url}">{Esc(entry.Title)}</a>.</p>
            </body>
            </html>

            """;

    /// <summary>The Markdown at a renamed how-to's old address with <c>.md</c> added: one line that names the new one.</summary>
    public static string RedirectMarkdown(HowTo entry) => $"This how-to is now at [{entry.Title}]({entry.Url}.md).\n";

    /// <summary>A string as a JSON value that is safe inside a script element: no <c>&lt;</c> can close the element early.</summary>
    private static string Json(string value)
    {
        var json = new StringBuilder("\"");
        foreach (var c in value)
        {
            json.Append(
                c switch
                {
                    '"' => "\\\"",
                    '<' => "\\u003c",
                    '\\' => "\\\\",
                    '\b' => "\\b",
                    '\f' => "\\f",
                    '\n' => "\\n",
                    '\r' => "\\r",
                    '\t' => "\\t",
                    < ' ' => $"\\u{(int)c:x4}",
                    _ => c.ToString(),
                }
            );
        }
        return json.Append('"').ToString();
    }

    [GeneratedRegex(@"<link rel=""preload""[^>]*>")]
    private static partial Regex Preload();

    [GeneratedRegex("^Engineering Lab: ")]
    private static partial Regex LabPrefix();

    [GeneratedRegex(@"<h1>(.+?)</h1>\s*<p class=""lede"">(.+?)</p>\s*<p class=""byline"">(.+?)</p>")]
    private static partial Regex FirstProjectHead();
}
