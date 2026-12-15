using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Acta.Emit.Features.Docs;

namespace Acta.Emit.Features.Learn;

/// <summary>
/// The other writers of the Learn section: every how-to as plain Markdown at its page's address with <c>.md</c> added,
/// the index of them all and of the tutorials, the section's sitemap, and the table of how-tos in the repository's
/// reference docs. The Markdown is written from the same parsed how-to as its page.
/// </summary>
internal sealed partial class LearnPages
{
    private static string Fence(string text, string lang = "csharp") => $"```{lang}\n{text}\n```\n";

    public const string Table = "docs/reference/how-tos.md";

    private static string PlainRows(IEnumerable<ShownRow> rows) => string.Join('\n', LearnText.Dedent(rows.Select(row => row.Source)));

    public string HowToMarkdown(HowTo entry)
    {
        var status = StatusOf(entry);
        string Linked(string text) => _text.MarkdownLinks(text, entry.Dir);
        var md = new StringBuilder($"# {entry.Title}\n\n{Linked(entry.Summary)}.\n\n");

        var steps = entry
            .Flow.Select(step =>
            {
                var key = step.Rows.Where(row => row.Emphasised).ToList();
                var where = $"`{step.File}`{(step.Part ? " (excerpt)" : "")}:\n\n";
                var lead =
                    key.Count > 0 && key.Count < step.Rows.Count ? $"The lines that matter:\n\n{Fence(PlainRows(key))}\nIn {where}" : where;
                return (step.Title, Text: (step.Prose.Length > 0 ? Linked(step.Prose) + "\n\n" : "") + lead + Fence(PlainRows(step.Rows)));
            })
            .ToList();
        var run = "From a clone of the repository, with the .NET 10 SDK:\n\n" + Fence(entry.Command, "bash") + "\n";
        if (entry.Prints is not null)
        {
            run += "Its output must contain:\n\n" + Fence(string.Join('\n', entry.Prints), "text") + "\n";
        }
        run += $"{status.Label}. {status.Text}\n";
        steps.Add((entry.Prints is not null ? "Run it and check the output" : "Run it", run));
        for (var n = 0; n < steps.Count; n++)
        {
            md.Append(CultureInfo.InvariantCulture, $"## {n + 1}. {steps[n].Title}\n\n{steps[n].Text}\n");
        }

        md.Append(CultureInfo.InvariantCulture, $"## Remember\n\n{string.Join('\n', entry.Rules.Select(rule => "- " + Linked(rule)))}\n\n");
        if (entry.Checks.Count > 0)
        {
            var questions = entry.Checks.Select(
                (check, n) =>
                    $"{n + 1}. {check.Question}\n{string.Join('\n', check.Options.Select((option, k) => $"   - {"abcdef"[k]}) {option}"))}\n   - Answer: {"abcdef"[check.Answer]}. {Linked(check.Why)}"
            );
            md.Append(CultureInfo.InvariantCulture, $"## Check yourself\n\n{string.Join('\n', questions)}\n\n");
        }
        if (entry.Notes.Length > 0)
        {
            var lab = entry.Lab ? LabNote + "\n\n" : "";
            md.Append(
                CultureInfo.InvariantCulture,
                $"## {NotesTitle(entry)}\n\n{lab}{Linked(SecondLevelHeading().Replace(entry.Notes, "### "))}\n\n"
            );
        }

        var helpers = entry.Helpers.Count > 0 ? $"\n\n{HelperNote(entry)}" : "";
        md.Append(
            CultureInfo.InvariantCulture,
            $"[View complete source on GitHub]({SourceUrl(entry)})\n\nVerified with every Acta release{helpers}\n\n"
        );
        if (entry.Onward is { } onward)
        {
            md.Append(CultureInfo.InvariantCulture, $"## Next\n\n- [{onward.Title}]({onward.Url}.md)\n");
        }
        return BlankRuns().Replace(md.ToString(), "\n\n").TrimEnd('\n') + "\n";
    }

    public string IndexMarkdown()
    {
        var md = new StringBuilder(
            "# Learn Acta: the tutorials and the how-tos\n\n> Each how-to teaches one task with a small compiled program from the Acta repository: the handler, the call that starts it, the command that runs it, and the lines it must print.\n\n"
        );
        var tutorials = Tutorials().Select(t => $"- [{t.Title}]({t.Twin}), {t.Time}: {t.Lede}");
        md.Append(
            CultureInfo.InvariantCulture,
            $"## Tutorials\n\nBuild an app step by step, break it, and watch it recover.\n\n{string.Join('\n', tutorials)}\n\n"
        );
        md.Append(
            CultureInfo.InvariantCulture,
            $"## The short tour\n\n{string.Join('\n', _library.Tour.Select((e, n) => $"{n + 1}. [{e.Title}]({e.Url}.md)"))}\n\n"
        );
        var lookAlikes = _library.LookAlikes.Select(pair =>
            $"- {pair.Ask}:\n{string.Join('\n', pair.Pick.Select(p => $"  - {p.When}: [{p.Entry.Title}]({p.Entry.Url}.md)"))}"
        );
        md.Append(CultureInfo.InvariantCulture, $"## Which one when\n\n{string.Join('\n', lookAlikes)}\n\n");
        foreach (var section in _library.Sections)
        {
            md.Append(CultureInfo.InvariantCulture, $"## {section.Title}\n\n{section.Blurb}\n\n");
            md.Append(
                string.Join('\n', section.Entries.Select(e => $"- [{e.Title}]({e.Url}.md): {_text.MarkdownLinks(e.Summary, e.Dir)}"))
                    + "\n\n"
            );
        }
        return md.ToString();
    }

    /// <summary>
    /// Search engines get every how-to and every generated tutorial. The rest of the site, the first project included, is
    /// in the hand-kept sitemap.
    /// </summary>
    public string SiteMap() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n"
        + string.Concat(
            _library
                .Ordered.Select(entry => entry.Url)
                .Concat(_library.Tutorials.Select(tutorial => tutorial.Url))
                .Select(url => $"  <url>\n    <loc>{Origin}{url}</loc>\n  </url>\n")
        )
        + "</urlset>\n";

    /// <summary>The table in the repository's reference docs: every how-to by number, with its page.</summary>
    public string TableDocument()
    {
        var md = new StringBuilder(
            "# The how-tos\n\nEvery how-to is a small program in [`learn/`](../../learn/) that teaches one task, numbered in bands so the set can grow without renumbering. Each has a page at [useacta.net/learn](https://useacta.net/learn), written from the same program: its title and its one-line summary are the program's opening comment.\n\nThis file is generated. Regenerate it with `dotnet run --project tools/Acta.Emit -- docs`.\n"
        );
        foreach (var band in _library.Bands)
        {
            md.Append(
                CultureInfo.InvariantCulture,
                $"\n## {band}\n\n| Number | Program | How to | What it shows |\n| --- | --- | --- | --- |\n"
            );
            foreach (var e in _library.ByFolder.Values.Where(e => e.Band == band).OrderBy(e => e.Folder, StringComparer.Ordinal))
            {
                md.Append(
                    CultureInfo.InvariantCulture,
                    $"| {e.Id} | [{e.Name}](../../{e.Dir}/) | [{e.ShortTitle}]({Origin}{e.Url}) | {(e.Lab ? "**Engineering Lab.** " : "")}{MarkdownEscape.Cell(LearnText.ReferenceLinks(e.Summary, e.Dir))} |\n"
                );
            }
        }
        return md.ToString();
    }

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankRuns();

    [GeneratedRegex("^## ", RegexOptions.Multiline)]
    private static partial Regex SecondLevelHeading();
}
