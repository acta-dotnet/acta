using System.Text.RegularExpressions;
using static Acta.Emit.Features.Learn.ListingColour;

namespace Acta.Emit.Features.Learn;

/// <summary>The library's front page, <c>/learn</c>: the four parts of Learn, the question, the look-alikes, and every section, folded.</summary>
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
                          <details class="topic" id="s-{section.Key}" data-section="{section.Key}">
                            <summary><h3>{Esc(
                        section.Title
                    )}</h3><span class="topic-done" data-progress></span><span class="topic-count">{section.Entries.Count} how-to{(
                        section.Entries.Count == 1 ? "" : "s"
                    )}</span><span class="topic-say">{Esc(section.Blurb)}</span></summary>
                            <ol class="entries">
                              {rows}
                            </ol>{more}
                          </details>
                    """;
            })
        );

        // The index the question on this page ranks, an entry per how-to, then one per tutorial. A result line shows its
        // address (u), title (t), section (s), summary (d) and Lab mark (m). The ranking, site/assets/learn-search.js,
        // reads the title and the summary too, with the search words of the sections file (k), the folder's name (f), the
        // API names the code of a how-to's steps uses (a), and the titles of its steps (x). A tutorial has neither of the
        // last two: they would carry it into every question its code touches.
        static string Entry(string u, string t, string s, string k, string f, string a, string x, string d, string m) =>
            $"{{\"u\":{Json(u)},\"t\":{Json(t)},\"s\":{Json(s)},\"k\":{Json(k)},\"f\":{Json(f)},\"a\":{Json(a)},\"x\":{Json(x)},\"d\":{Json(d)},\"m\":{Json(m)}}}";
        var entries = _library
            .Ordered.Select(e =>
                Entry(
                    e.Url,
                    e.Title,
                    e.Section.Title,
                    _library.SearchWords[e.Folder],
                    e.Name,
                    string.Join(' ', e.ApiNames),
                    string.Join(' ', e.Flow.Select(step => step.Title)),
                    LearnText.Plain(e.Summary),
                    e.Lab ? "Lab" : ""
                )
            )
            .Concat(
                _library.Tutorials.Select(t =>
                    Entry(t.Url, LearnText.Plain(t.Title), "Tutorial", t.SearchWords, t.Name, "", "", LearnText.Plain(t.Lede), "")
                )
            )
            .Append(Entry(_firstProject.Url, _firstProject.Title, "Tutorial", "", "", "", "", _firstProject.Lede, ""));
        var index = $"[{string.Join(',', entries)}]";
        var tour = string.Concat(_library.Tour.Select(e => $"<li><a href=\"{e.Url}\" data-id=\"{e.Id}\">{Esc(e.ShortTitle)}</a></li>"));
        var tutorials = string.Concat(
            Tutorials().Select(t => $"<li><a href=\"{t.Url}\">{Esc(t.Title)}</a><span>{Esc(t.Time)}</span></li>")
        );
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
        var body = $"""
                <header class="wrap page-head learn-head">
                  <p class="record">learn acta</p>
                  <h1>Tutorials and how-tos.</h1>
                </header>

                <section class="wrap doors" aria-label="The parts of Learn">
                  <div class="door" id="tutorials">
                    <h2>Tutorials</h2>
                    <span>Build an app step by step, break it, and watch it recover.</span>
                    <ul class="door-list">{tutorials}</ul>
                  </div>
                  <div class="door" id="how-tos">
                    <h2>How-tos</h2>
                    <span>One task, one small program you can run. Take the short tour, the how-tos that cover the model end to end, in order:</span>
                    <ol class="tour">{tour}</ol>
                    <a class="door-more" href="#sections">Then every section below</a>
                  </div>
                  <a class="door" href="/hosting">
                    <h2>Hosting</h2>
                    <span>One process, several services, a database per region.</span>
                    <span class="door-more">See the layouts</span>
                  </a>
                  <a class="door" href="/choosing">
                    <h2>Choosing</h2>
                    <span>When Acta fits, and when another tool is the better pick.</span>
                    <span class="door-more">Compare the tools</span>
                  </a>
                </section>

                <section class="wrap ask">
                  <h2 class="ask-title"><label for="ask">How do I …?</label></h2>
                  <span class="ask-field"><input id="ask" type="search" autocomplete="off" spellcheck="false" enterkeyhint="go" placeholder="wait for an approval" aria-controls="ask-results" /></span>
                  <div class="ask-results" id="ask-results" role="region" aria-live="polite" hidden></div>
                  <p class="ask-try"><span>Try</span>
                    <button type="button" data-ask="run a job at 08:00 Berlin time">run a job at 08:00 Berlin time</button>
                    <button type="button" data-ask="keep a service in sync">keep a service in sync</button>
                    <button type="button" data-ask="hold a sign-up until it is confirmed">hold a sign-up until it is confirmed</button>
                    <button type="button" data-ask="wait for an approval">wait for an approval</button>
                    <button type="button" data-ask="stop retrying after three attempts">stop retrying after three attempts</button>
                  </p>
                  <p class="lede">Every answer is a short how-to: the handler, the call that starts it, the command that runs it, and the lines it must print. The code is lifted from programs in the Acta repository, and each page says how its program is checked.</p>
                </section>

                <section class="wrap choices">
                  <details class="topic">
                    <summary><h2>Choose the right how-to</h2><span class="topic-say">When two how-tos look alike, this tells them apart.</span></summary>
                    <dl class="choice-list" id="which-one" tabindex="-1">
                    {lookAlikes}
                    </dl>
                  </details>
                </section>

                <section class="wrap sections" id="sections">
                  <div class="sections-head">
                    <h2>How-tos by topic</h2>
                    <p>Start at the top of each topic.</p>
                    <button class="button" type="button" data-open-topics hidden>Open all topics</button>
                  </div>
                  <div class="topics">
            {sections}
                  </div>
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
            "Learn Acta · tutorials and how-tos for durable workflows and jobs in .NET",
            "Tutorials that build an app, break it and watch it recover, and short how-tos for one task at a time: the handler, the call that starts it, the command that runs it, and the output it must print.",
            "/learn",
            "/learn/index.md",
            body,
            [
                $"{{\"@context\":\"https://schema.org\",\"@type\":\"CollectionPage\",\"name\":\"Learn Acta\",\"url\":{Json(Origin + "/learn")},\"inLanguage\":\"en\",\"about\":{AboutActa}}}",
            ],
            search: true
        );
    }

    [GeneratedRegex("<a [^>]*>|</a>")]
    private static partial Regex Anchor();
}
