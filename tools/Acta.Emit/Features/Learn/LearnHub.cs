using System.Text.RegularExpressions;
using static Acta.Emit.Features.Learn.CSharpColour;

namespace Acta.Emit.Features.Learn;

/// <summary>The library's front page, <c>/learn</c>: the question, the doors, the look-alikes, and every section.</summary>
internal sealed partial class LearnPages
{
    private string HowToRow(HowTo entry) =>
        $"<li><a class=\"entry\" href=\"{entry.Url}\" data-id=\"{entry.Id}\"><span class=\"entry-step\">{entry.Step}</span><span class=\"entry-text\"><span class=\"entry-title\">{Esc(entry.ShortTitle)}</span><span class=\"entry-note\">{Anchor().Replace(_text.Inline(entry.Summary, entry.Dir), "")}</span></span><span class=\"entry-marks\">{Marks(entry)}</span></a></li>";

    public string Hub()
    {
        var sections = string.Join(
            '\n',
            _library.Sections.Select(section =>
            {
                var rows = string.Join("\n          ", section.Entries.Select(HowToRow));
                var more = section.MoreHref is null
                    ? ""
                    : $"\n        <a class=\"golink section-more\" href=\"{section.MoreHref}\">{Esc(section.MoreText!)}</a>";
                return $"""
                          <div class="learn-section" id="s-{section.Key}" data-section="{section.Key}">
                            <div class="learn-section-head">
                              <h3>{Esc(section.Title)}</h3>
                              <p>{Esc(section.Blurb)}</p>
                              <p class="section-progress" data-progress></p>
                            </div>
                            <ol class="entries">
                              {rows}
                            </ol>{more}
                          </div>
                    """;
            })
        );

        // The index the question on this page ranks, an entry per how-to. A result line shows its address (u), title (t),
        // section (s), summary (d) and Lab mark (m). The ranking, site/assets/learn-search.js, reads the title and the
        // summary too, with the search words of the sections file (k), the folder's name (f), the API names the code of
        // its steps uses (a), and the titles of its steps (x).
        var index =
            "["
            + string.Join(
                ',',
                _library.Ordered.Select(e =>
                    $"{{\"u\":{Json(e.Url)},\"t\":{Json(e.ShortTitle)},\"s\":{Json(e.Section.Title)},\"k\":{Json(_library.SearchWords[e.Folder])},\"f\":{Json(e.Name)},\"a\":{Json(string.Join(' ', e.ApiNames))},\"x\":{Json(string.Join(' ', e.Flow.Select(step => step.Title)))},\"d\":{Json(LearnText.Plain(e.Summary))},\"m\":{Json(e.Lab ? "Lab" : "")}}}"
                )
            )
            + "]";
        var tour = string.Concat(_library.Tour.Select(e => $"<li><a href=\"{e.Url}\" data-id=\"{e.Id}\">{Esc(e.ShortTitle)}</a></li>"));
        var lookAlikes = string.Join(
            "\n        ",
            _library.LookAlikes.Select(pair =>
            {
                var picks = string.Concat(
                    pair.Pick.Select(p =>
                        $"<li><span>{Esc(char.ToUpperInvariant(p.When[0]) + p.When[1..])}</span><a href=\"{p.Entry.Url}\" data-id=\"{p.Entry.Id}\">{Esc(p.Entry.ShortTitle)}</a></li>"
                    )
                );
                return $"<div><dt>{Esc(pair.Ask)}</dt><dd><ul>{picks}</ul></dd></div>";
            })
        );
        var jump = string.Concat(_library.Sections.Select(s => $"<a href=\"#s-{s.Key}\">{Esc(s.Title)}</a>"));
        var body = $"""
                <header class="wrap page-head ask">
                  <p class="record">learn acta</p>
                  <h1 class="ask-title"><label for="ask">How do I</label><span class="ask-field"><input id="ask" type="search" autocomplete="off" spellcheck="false" enterkeyhint="go" placeholder="wait for an approval" aria-controls="ask-results" /></span><span class="ask-tail">?</span></h1>
                  <p class="ask-try"><span>Try</span>
                    <button type="button" data-ask="run a job at 08:00 Berlin time">run a job at 08:00 Berlin time</button>
                    <button type="button" data-ask="keep a service in sync">keep a service in sync</button>
                    <button type="button" data-ask="hold a sign-up until it is confirmed">hold a sign-up until it is confirmed</button>
                    <button type="button" data-ask="wait for an approval">wait for an approval</button>
                    <button type="button" data-ask="stop retrying after three attempts">stop retrying after three attempts</button>
                  </p>
                  <div class="ask-results" id="ask-results" role="region" aria-live="polite" hidden></div>
                  <p class="lede">Every answer is a short how-to: the handler, the call that starts it, the command that runs it, and the lines it must print. The code is lifted from programs in the Acta repository, and each page says how its program is checked.</p>
                </header>

                <section class="wrap doors" aria-label="Where to start">
                  <a class="door" href="/learn/first-project">
                    <b>Build the first project</b>
                    <span>About an hour. A report service that retries, records its progress, and finishes the same job after you kill the process.</span>
                    <i>Start the tutorial</i>
                  </a>
                  <div class="door">
                    <b>Take the short tour</b>
                    <span>The how-tos that cover the model end to end, in order.</span>
                    <ol class="tour">{tour}</ol>
                  </div>
                </section>

                <section class="wrap choices" id="which-one">
                  <p class="record">which one when</p>
                  <h2>When two how-tos look alike, this tells them apart.</h2>
                  <dl class="choice-list">
                    {lookAlikes}
                  </dl>
                </section>

                <section class="wrap sections" id="how-tos">
                  <p class="record">the how-tos, section by section</p>
                  <h2>Each section goes in order. Start at the top and stop when you have what you need.</h2>
                  <nav class="section-jump" aria-label="Sections">{jump}</nav>
            {sections}
                  <p class="hint sections-ask">Looking for a how-to that is not here? <a href="{Repository}/issues/new">Tell us what you were trying to do</a>, and it becomes the next one.</p>
                </section>

                <section class="wrap" id="more">
                  <p class="record">keep going</p>
                  <h2>Explainers you can play with, and the guides behind the how-tos.</h2>
                  <ul class="next-links wide">
                    <li><a href="/how-it-works">How Acta works</a><span>One job model for everything that outlives the request, in ten questions.</span></li>
                    <li><a href="/engine">Inside one worker</a><span>How one worker claims, runs, and finalizes a job.</span></li>
                    <li><a href="/fleet">Workers and recovery</a><span>Add as many workers as you like. They share the work through your database.</span></li>
                    <li><a href="/gates">Order and limits</a><span>Choose which jobs run in order, how many run at once, and how often they start.</span></li>
                    <li><a href="{Repository}/blob/main/docs/first-job.md">Your first job, end to end</a><span>Install Acta and run a durable job in your own app, then read, explain, cancel, and test it.</span></li>
                    <li><a href="{Repository}/blob/main/docs/developer-guide.md">Developer guide</a><span>How to understand, write, configure, and test jobs.</span></li>
                    <li><a href="{Repository}/blob/main/docs/scheduling.md">Scheduling and calendars</a><span>How a schedule becomes work, and what happens to the occurrences it missed.</span></li>
                    <li><a href="{Repository}/blob/main/docs/operator-guide.md">Operator guide</a><span>How to deploy, monitor, control, and troubleshoot Acta.</span></li>
                  </ul>
                </section>
                <script type="application/json" id="how-to-index">{index}</script>
            """;
        return Page(
            "Learn Acta · how-tos for durable workflows and jobs in .NET",
            "How to do one thing at a time with Acta: short how-tos with the handler, the call that starts it, the command that runs it, and the output it must print. Sectioned from the first job to production.",
            "/learn",
            "/learn/index.md",
            body,
            [
                $"{{\"@context\":\"https://schema.org\",\"@type\":\"CollectionPage\",\"name\":\"Learn Acta\",\"url\":{Json(Origin + "/learn")},\"inLanguage\":\"en\",\"about\":{{\"@type\":\"SoftwareSourceCode\",\"name\":\"Acta\",\"programmingLanguage\":\"C#\",\"codeRepository\":{Json(Repository)}}}}}",
            ],
            search: true
        );
    }

    [GeneratedRegex("<a [^>]*>|</a>")]
    private static partial Regex Anchor();
}
