using System.Text.RegularExpressions;
using Acta.Emit.Features.Learn;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Learn;

/// <summary>
/// A how-to page marks the stored names and the settings in its code, and <c>site/assets/learn.js</c> holds the card
/// each mark shows. The names the colourer marks are the public API's, every setting and option it marks has a card,
/// and a card that names a default names the product's.
/// </summary>
public sealed partial class HowToCardTests
{
    private const string Script = "site/assets/learn.js";

    private static readonly string Root = IntegrationConfig.FindRepoRoot();

    [Fact]
    public void Every_name_the_colourer_marks_is_declared_by_the_public_api()
    {
        Assert.NotEmpty(CSharpColour.Settings);
        Assert.NotEmpty(CSharpColour.Options);
        Assert.NotEmpty(CSharpColour.ContractCalls);
        var surface = ReadRepositoryFile(LearnApi.SurfaceFile);
        var settings = Names(MembersOf(surface, "JobAttribute") + MembersOf(surface, "ScheduleAttribute"), InitProperty());
        var options = Names(MembersOf(surface, "JobEnqueueOptionsBuilder"), Method());

        var missing = CSharpColour
            .Settings.Where(name => !settings.Contains(name))
            .Select(name => $"the setting {name}, a property of JobAttribute or ScheduleAttribute")
            .Concat(
                CSharpColour
                    .Options.Where(name => !options.Contains(name))
                    .Select(name => $"the option {name}, a method of JobEnqueueOptionsBuilder")
            )
            .Concat(
                CSharpColour
                    .ContractCalls.Keys.Where(name => !Declares(surface, name))
                    .Select(name => $"the call {name}, a method or an attribute")
            )
            .ToList();

        Assert.True(missing.Count == 0, $"{LearnApi.SurfaceFile} does not declare:\n  " + string.Join("\n  ", missing));
    }

    [Fact]
    public void Every_setting_and_option_the_colourer_marks_has_a_card()
    {
        var cards = Cards("settings");

        var missing = CSharpColour
            .Settings.Concat(CSharpColour.Options)
            .Select(CSharpColour.Kebab)
            .Append("expression")
            .Where(key => !cards.ContainsKey(key))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0, $"No card in the settings of {Script} for:\n  " + string.Join("\n  ", missing));
    }

    [Fact]
    public void Every_kind_of_stored_name_the_colourer_marks_has_a_card()
    {
        var cards = Cards("contracts");

        var missing = CSharpColour
            .ContractCalls.Values.Distinct()
            .Where(kind => !cards.ContainsKey(kind))
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0, $"No card in the contracts of {Script} for:\n  " + string.Join("\n  ", missing));
    }

    [Fact]
    public void A_card_that_names_a_default_names_the_products()
    {
        var job = new JobAttribute("card");
        var schedule = new ScheduleAttribute("card", "5m");
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["max-attempts"] = $"Unset is {job.MaxAttempts}.",
            ["execution-timeout"] =
                $"{TimeSpan.FromSeconds(JobDefinitionRegistration.DefaultExecutionTimeoutSeconds).TotalMinutes} minutes when unset",
            ["deadline-behavior"] = $"`{job.DeadlineBehavior}`, the default",
            ["job-retention"] = $"`JobsOptions.Retention`, {new JobsOptions().Retention.TotalDays} days",
            ["event-recording"] = $"`{job.EventRecording}`, the default",
            ["scheduled-delivery"] = $"`{job.ScheduledDelivery}`, the default",
            ["firing-failure-policy"] = $"`{job.FiringFailurePolicy}`, the default",
            ["alert-profile"] = $"`{job.AlertProfile}`, the default",
            ["time-zone-id"] = $"Unset is {schedule.TimeZoneId}.",
            ["misfire-strategy"] = $"`{schedule.MisfireStrategy}`, the default",
            ["max-outstanding"] = $"{schedule.MaxOutstanding} unless stated",
            ["full-behavior"] = $"`{schedule.FullBehavior}`, the default",
        };
        var cards = Cards("settings");

        var wrong = defaults
            .Where(pair => !cards.TryGetValue(pair.Key, out var card) || !card.Contains(pair.Value, StringComparison.Ordinal))
            .Select(pair => $"{pair.Key} must say: {pair.Value}")
            .ToList();
        Assert.True(wrong.Count == 0, $"A card in {Script} names another default than the product:\n  " + string.Join("\n  ", wrong));

        // The backoff card writes the default in its short form, which must parse to the product's policy.
        var backoff = UnsetBackoff().Match(cards["backoff"]);
        Assert.True(backoff.Success, $"The backoff card in {Script} no longer names its default as Unset is `\"...\"`.");
        Assert.Equal(Backoff.Parse(JobDefinitionRegistration.DefaultBackoffExpression), Backoff.Parse(backoff.Groups[1].Value));
    }

    [Theory]
    [InlineData("[assembly: JobNamespace(\"billing\")]")]
    [InlineData("[assembly: Acta.JobNamespace(\"billing\")]")]
    [InlineData("[JobNamespace(\"billing\")]\npublic sealed class BillingJobs;")]
    [InlineData("acta.OverrideNamespace<BillingJobs>(\"billing\");")]
    public void A_namespace_is_marked_as_a_contract(string code)
    {
        Assert.Contains(
            "data-ct=\"namespace\" tabindex=\"0\"><span class=\"s\">&quot;billing&quot;</span></span>",
            CSharpColour.Colour(code),
            StringComparison.Ordinal
        );
    }

    [Theory]
    [InlineData("acta.Run<BillingJobs>(\"billing\");")]
    [InlineData("acta.Reference<BillingJobs>(\"billing\");")]
    [InlineData("await ctx.TryGetVariableAsync(\"cart\");")]
    public void A_string_passed_to_a_call_the_public_api_does_not_have_is_not_marked(string code)
    {
        Assert.DoesNotContain("data-ct", CSharpColour.Colour(code), StringComparison.Ordinal);
    }

    [Fact]
    public void A_setting_whose_value_runs_over_several_lines_is_marked_on_its_name()
    {
        var html = CSharpColour.Colour("[Job(\n    \"greet\",\n    Backoff =\n        \"1m..1h\"\n)]");

        Assert.Contains("<span class=\"st\" data-st=\"backoff\" tabindex=\"0\">Backoff</span> =", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        "await jobs.EnqueueAsync(order, ct);",
        "<span class=\"k\">await</span> jobs.<span class=\"f\">EnqueueAsync</span>(order, ct);"
    )]
    [InlineData(
        "var wait = TimeSpan.FromDays(7);",
        "<span class=\"k\">var</span> wait = <span class=\"t\">TimeSpan</span>.<span class=\"f\">FromDays</span>(<span class=\"n\">7</span>);"
    )]
    [InlineData("List<Order> late = [];", "<span class=\"t\">List</span>&lt;<span class=\"t\">Order</span>&gt; late = [];")]
    [InlineData(
        "Log($\"{order.Id} is late\"); // again",
        "<span class=\"f\">Log</span>(<span class=\"s\">$&quot;</span>{order.Id}<span class=\"s\"> is late</span><span class=\"s\">&quot;</span>); <span class=\"c\">// again</span>"
    )]
    [InlineData("/* one\ntwo */", "<span class=\"c\">/* one</span>\n<span class=\"c\">two */</span>")]
    public void A_listing_is_coloured_by_what_each_name_is(string code, string html) => Assert.Equal(html, CSharpColour.Colour(code));

    [Fact]
    public void Colouring_a_program_changes_none_of_its_text_and_closes_every_span_on_its_line()
    {
        foreach (var path in Directory.EnumerateFiles(Path.Combine(Root, "learn", "tutorials"), "*.cs", SearchOption.AllDirectories))
        {
            var program = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
            // An excerpt can begin and end anywhere, so the middle of the program stands for one.
            foreach (var code in new[] { program, program[(program.Length / 3)..(program.Length / 2)] })
            {
                var html = CSharpColour.Colour(code);

                Assert.Equal(ListingColour.Esc(code), Regex.Replace(html, "</?span[^>]*>", ""));
                Assert.All(html.Split('\n'), line => Assert.Equal(Regex.Count(line, "<span"), Regex.Count(line, "</span>")));
            }
        }
    }

    [Fact]
    public void A_terminal_shows_the_command_and_its_switches() =>
        Assert.Equal(
            "<span class=\"f\">dotnet</span> run <span class=\"k\">--project</span> learn/001 <span class=\"c\"># once</span>",
            ListingColour.Colour("bash", "dotnet run --project learn/001 # once")
        );

    private static string ReadRepositoryFile(string relative) =>
        File.ReadAllText(Path.Combine(Root, relative)).Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>The member lines the surface lists under the type <c>Acta.<paramref name="type"/></c>.</summary>
    private static string MembersOf(string surface, string type)
    {
        var block = Regex.Match(surface, $@"^\S[^\n]* Acta\.{Regex.Escape(type)}(?: [^\n]*)?\n((?: [^\n]*\n)*)", RegexOptions.Multiline);
        Assert.True(block.Success, $"{LearnApi.SurfaceFile} has no type Acta.{type}");
        return block.Groups[1].Value;
    }

    private static HashSet<string> Names(string members, Regex member) =>
        member.Matches(members).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether the surface declares a method named <paramref name="name"/>, or an attribute code writes by that name.</summary>
    private static bool Declares(string surface, string name) =>
        Regex.IsMatch(
            surface,
            $@"^ [^\n]*[ .]{Regex.Escape(name)}(?:<[^>\n]+>)?\(|^\S[^\n]*\.{Regex.Escape(name)}Attribute\b",
            RegexOptions.Multiline
        );

    /// <summary>The cards of the page script's object <paramref name="name"/> by key, each as the script writes its text.</summary>
    private static Dictionary<string, string> Cards(string name)
    {
        var script = ReadRepositoryFile(Script);
        var start = script.IndexOf($"const {name} = {{", StringComparison.Ordinal);
        Assert.True(start >= 0, $"{Script} no longer holds its {name} object");
        var cards = script[start..script.IndexOf("\n  };", start, StringComparison.Ordinal)];
        return Card()
            .Matches(cards)
            .ToDictionary(
                match => match.Groups["key"].Value,
                match => match.Groups["text"].Value.Replace("\\'", "'", StringComparison.Ordinal),
                StringComparer.Ordinal
            );
    }

    [GeneratedRegex(@"(\w+) \{ get;init; \}")]
    private static partial Regex InitProperty();

    [GeneratedRegex(@"(\w+)\(")]
    private static partial Regex Method();

    [GeneratedRegex(@"^ *'?(?<key>[a-z][a-z-]*)'?: \[(?<text>.+)\],$", RegexOptions.Multiline)]
    private static partial Regex Card();

    [GeneratedRegex(@"Unset is `""([^""]+)""`")]
    private static partial Regex UnsetBackoff();
}
