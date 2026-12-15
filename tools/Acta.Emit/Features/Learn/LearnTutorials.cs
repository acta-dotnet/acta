using System.Globalization;
using System.Text;
using static Acta.Emit.Features.Learn.ListingColour;

namespace Acta.Emit.Features.Learn;

/// <summary>
/// A tutorial's page and its Markdown twin, in the first project's long form: the title, the lede and the byline, what
/// the tutorial opens with, the list of its parts, then the parts, each <c>&lt;!-- learn: --&gt;</c> line replaced by the
/// code or the drawing it names.
/// </summary>
internal sealed partial class LearnPages
{
    public string TutorialPage(Tutorial tutorial)
    {
        var contents = string.Concat(
            tutorial.Parts.Select(part => $"<li><a href=\"#{part.Id}\">{Esc(LearnText.Plain(part.Title))}</a></li>")
        );
        var parts = string.Concat(
            tutorial.Parts.Select(
                (part, n) =>
                    $"<section id=\"{part.Id}\" aria-labelledby=\"{part.Id}-title\">\n<h2 id=\"{part.Id}-title\"><span class=\"step-n\">{n + 1}</span>{_text.Inline(part.Title, tutorial.Dir)}</h2>\n{TutorialBlocks(tutorial, part.Body)}</section>\n"
            )
        );
        var opening = TutorialBlocks(tutorial, tutorial.Opening);
        var body = $"""
                <header class="wrap page-head">
                  <p class="record"><a href="/learn">learn acta</a><span aria-hidden="true">/</span><a href="/learn#tutorials">tutorial</a></p>
                  <h1>{_text.Inline(tutorial.Title, tutorial.Dir)}</h1>
                  <p class="lede">{_text.Inline(tutorial.Lede, tutorial.Dir)}</p>
                  <p class="byline">{Esc(tutorial.Byline)}</p>
                  <img class="head-picture" src="/assets/pictures/{tutorial.Name}.svg" alt="" />
                </header>
                <article class="article">
            {opening}{UnderOpening(tutorial, opening + parts)}      <nav class="contents" aria-labelledby="contents-title">
                    <h2 id="contents-title">In this tutorial</h2>
                    <ol>{contents}</ol>
                  </nav>
            {parts}<div class="source-link"><p><a href="{Repository}/tree/main/{tutorial.Dir}">View complete source on GitHub</a></p>
            <p>Verified with every Acta release</p></div>
                </article>
            """;

        var title = LearnText.Plain(tutorial.Title);
        var url = Origin + tutorial.Url;
        var description = $"A tutorial for Acta, durable execution for .NET. {LearnText.Plain(tutorial.Lede)}";
        string[] structuredData =
        [
            $"{{\"@context\":\"https://schema.org\",\"@type\":\"TechArticle\",\"headline\":{Json(title)},\"description\":{Json(description)},\"url\":{Json(url)},\"inLanguage\":\"en\",\"isPartOf\":{{\"@type\":\"CollectionPage\",\"name\":\"Learn Acta\",\"url\":{Json(Origin + "/learn")}}},\"about\":{AboutActa}}}",
            $"{{\"@context\":\"https://schema.org\",\"@type\":\"BreadcrumbList\",\"itemListElement\":[{{\"@type\":\"ListItem\",\"position\":1,\"name\":\"Learn Acta\",\"item\":{Json(Origin + "/learn")}}},{{\"@type\":\"ListItem\",\"position\":2,\"name\":{Json(title)},\"item\":{Json(url)}}}]}}",
        ];
        return Page(
            $"{title} · Acta, durable execution for .NET",
            description,
            tutorial.Url,
            tutorial.Url + ".md",
            body,
            structuredData,
            card: tutorial.Card is { } card ? (card, title) : null
        );
    }

    public string TutorialMarkdown(Tutorial tutorial)
    {
        var md = new StringBuilder($"# {tutorial.Title}\n\n{_text.MarkdownLinks(tutorial.Lede, tutorial.Dir)}\n\n{tutorial.Byline}\n\n");
        foreach (var part in tutorial.Parts.Prepend(new TutorialPart("", "", tutorial.Opening)))
        {
            md.Append(part.Title.Length > 0 ? $"## {part.Title}\n\n" : "");
            foreach (var piece in Pieces(tutorial, part.Body))
            {
                md.Append(
                    piece switch
                    {
                        { Drawing: { } drawing } => $"Drawing: {drawing.Label}\n\n",
                        { Listing: { } listing } => $"`{listing.File}`{(listing.Whole ? "" : " (excerpt)")}:\n\n{Fence(listing.Code)}\n",
                        _ => _text.MarkdownLinks(piece.Text, tutorial.Dir) + "\n\n",
                    }
                );
            }
        }
        md.Append(
            CultureInfo.InvariantCulture,
            $"[View complete source on GitHub]({Repository}/tree/main/{tutorial.Dir})\n\nVerified with every Acta release\n"
        );
        return BlankRuns().Replace(md.ToString(), "\n\n").TrimEnd('\n') + "\n";
    }

    private string TutorialBlocks(Tutorial tutorial, string body) =>
        string.Concat(
            Pieces(tutorial, body)
                .Select(piece =>
                    piece switch
                    {
                        { Drawing: { } drawing } => $"<figure class=\"drawing\">{drawing.Markup}</figure>\n",
                        { Listing: { } listing } => Fold(
                            piece.Folded,
                            listing,
                            LearnText.Listing(
                                listing.File,
                                listing.Whole ? "" : "excerpt",
                                "csharp",
                                Banded(listing.Code, listing.Calls.Contains)
                            )
                        ),
                        _ => _text.Blocks(piece.Text, tutorial.Dir, shift: 0),
                    }
                )
        );

    /// <summary>
    /// What stands under a tutorial's opening: where the whole program is, and what the band and the underline in the
    /// page's listings mean.
    /// </summary>
    private static string UnderOpening(Tutorial tutorial, string page)
    {
        string?[] says =
        [
            page.Contains("class=\"hl\"", StringComparison.Ordinal) ? "The highlighted lines are where this code calls Acta." : null,
            HasHints(page) ? HintLegend : null,
        ];
        var legend = string.Join(' ', says.OfType<string>());
        return $"<p class=\"under-code\"><a href=\"{Repository}/tree/main/{tutorial.Dir}\">View complete source on GitHub</a><span>Verified with every Acta release</span></p>\n"
            + (legend.Length > 0 ? $"<p class=\"ct-legend\">{legend}</p>\n" : "");
    }

    /// <summary>
    /// Code a reader pastes without studying it, shown closed under its file name and its length, in the site's fold.
    /// </summary>
    private static string Fold(bool folded, TutorialListing listing, string shown) =>
        folded
            ? $"<details class=\"fold\"><summary><b>{Esc(listing.File)}</b><span>{listing.Code.Split('\n').Length} lines. Open it to read it or copy it.</span></summary>\n{shown}</details>\n"
            : shown;

    /// <summary>
    /// A part's Markdown cut at its <c>&lt;!-- learn: --&gt;</c> lines: the text between them, and the code or the drawing
    /// each one names.
    /// </summary>
    private static IEnumerable<(string Text, TutorialListing? Listing, TutorialDrawing? Drawing, bool Folded)> Pieces(
        Tutorial tutorial,
        string body
    )
    {
        var text = new List<string>();
        foreach (var line in body.Split('\n'))
        {
            var shown = LearnLibrary.ShowLine().Match(line);
            if (!shown.Success)
            {
                text.Add(line);
                continue;
            }
            yield return (string.Join('\n', text), null, null, false);
            text.Clear();
            var name = shown.Groups[1].Value;
            yield return tutorial.Drawings.TryGetValue(name, out var drawing)
                ? ("", null, drawing, false)
                : ("", tutorial.Listings[name], null, shown.Groups[2].Success);
        }
        yield return (string.Join('\n', text), null, null, false);
    }
}
