using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0160 reports a step of one fixed name that reads its idempotency key, plain or with a constant discriminator, in
/// the handler of a permanent job that resets its state, and leaves alone every handler in which one of the four is
/// missing or cannot be read.
/// </summary>
public sealed class RepeatedStepKeyAnalyzerTests
{
    private const string Permanent = "[Job(\"charge-plan\", ScheduledDelivery = ScheduledDelivery.Permanent)]";

    [Theory]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.ResetStateAsync(); await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey));")]
    [InlineData("await ctx.RunStepAsync($\"charge\", async step => { await Pay(step.IdempotencyKey); }); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor(\"capture\"))); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor(Capture))); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor($\"capture\"))); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(Capture, step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(body: step => Pay(step.IdempotencyKey), name: \"charge\"); await ctx.ResetStateAsync();")]
    [InlineData(
        "await ctx.RunStepAsync(\"charge\", (Func<StepContext, Task>)(step => Pay(step.IdempotencyKey))); await ctx.ResetStateAsync();"
    )]
    [InlineData(
        "await ctx.RunStepAsync(\"charge\", new Func<StepContext, Task>(step => Pay(step.IdempotencyKey))); await ctx.ResetStateAsync();"
    )]
    [InlineData("var id = await ctx.RunStepAsync(\"charge\", step => PayFor(step.IdempotencyKey)); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunDbStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();")]
    [InlineData(
        "if (period != name) { await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); } await ctx.ResetStateAsync();"
    )]
    public async Task A_fixed_name_whose_body_reads_a_fixed_key_is_reported(string body) =>
        Assert.Single(await AnalyzeAsync(Permanent, body));

    // A name or a discriminator that holds something of the firing gives each firing a key of its own, and one built at
    // run time is not read.
    [Theory]
    [InlineData("await ctx.RunStepAsync($\"charge.f{ctx.FiringId:N}\", step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync($\"charge-{period}\", step => Pay(step.IdempotencyKeyFor(Capture))); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(name, step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor(period))); await ctx.ResetStateAsync();")]
    [InlineData(
        "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor($\"{ctx.FiringId:N}\"))); await ctx.ResetStateAsync();"
    )]
    public async Task A_name_or_a_discriminator_of_the_firing_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(Permanent, body));

    // A body that sends no key repeats nothing at a provider, and a body the handler does not hold is not read.
    [Theory]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Task.CompletedTask); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(\"charge\", () => Pay(Capture)); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(\"charge\", Record); await ctx.ResetStateAsync();")]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Record(step)); await ctx.ResetStateAsync();")]
    [InlineData(
        "Func<StepContext, Task> body = step => Pay(step.IdempotencyKey); await ctx.RunStepAsync(\"charge\", body); await ctx.ResetStateAsync();"
    )]
    public async Task A_body_that_reads_no_key_of_its_own_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(Permanent, body));

    // Without a reset a permanent job's recorded step is replayed and sends nothing, and every other job runs once. A
    // reset in a method the handler calls, in a local function or in a lambda is one the handler's statements do not show.
    [Theory]
    [InlineData(Permanent, "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey));")]
    [InlineData(Permanent, "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); await Reset(ctx);")]
    [InlineData(Permanent, "Task Clear() => ctx.ResetStateAsync(); await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey));")]
    [InlineData(
        Permanent,
        "Func<Task> clear = () => ctx.ResetStateAsync(); await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey));"
    )]
    [InlineData(
        "[Job(\"charge-plan\")]",
        "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();"
    )]
    [InlineData(
        "[Job(\"charge-plan\", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]",
        "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();"
    )]
    [InlineData("", "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();")]
    public async Task A_job_that_is_not_permanent_or_does_not_reset_is_quiet(string attribute, string body) =>
        Assert.Empty(await AnalyzeAsync(attribute, body));

    // The inner body reads the key of the outer step, so the outer name is the one whose key repeats.
    [Fact]
    public async Task A_key_read_in_a_nested_step_is_reported_at_the_step_it_belongs_to()
    {
        var diagnostic = Assert.Single(
            await AnalyzeAsync(
                Permanent,
                "await ctx.RunStepAsync(\"outer\", async outer => await ctx.RunStepAsync(\"inner\", inner => Pay(outer.IdempotencyKey))); await ctx.ResetStateAsync();"
            )
        );
        var source = await diagnostic.Location.SourceTree!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Equal("\"outer\"", source.ToString(diagnostic.Location.SourceSpan));
    }

    [Fact]
    public async Task The_report_names_the_step_and_shows_a_name_per_firing()
    {
        var diagnostic = Assert.Single(
            await AnalyzeAsync(
                Permanent,
                "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKey)); await ctx.ResetStateAsync();"
            )
        );
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        var message = diagnostic.GetMessage();
        Assert.Contains("\"charge\"", message, StringComparison.Ordinal);
        Assert.Contains("$\"charge.f{ctx.FiringId:N}\"", message, StringComparison.Ordinal);
    }

    private static async Task<Diagnostic[]> AnalyzeAsync(string attribute, string body)
    {
        var source = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Acta;

            namespace AnalyzerTests;

            public static class Handler
            {
                private const string Capture = "capture";

                {{attribute}}
                public static async Task Run(JobContext ctx, string name, string period, CancellationToken ct)
                {
                    {{body}}
                }

                private static Task Pay(string key) => Task.CompletedTask;

                private static Task<string> PayFor(string key) => Task.FromResult(key);

                private static Task Record(StepContext step) => Pay(step.IdempotencyKey);

                private static Task Reset(JobContext ctx) => ctx.ResetStateAsync();
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Append(typeof(JobContext).Assembly.Location)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => TestReferences.FromFile(path));
        var compilation = CSharpCompilation.Create(
            "AnalyzerTests",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        var diagnostics = await compilation.WithAnalyzers([new RepeatedStepKeyAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        // An analyzer that threw is reported as AD0001, and a quiet case must not pass on it.
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0160")];
    }
}
