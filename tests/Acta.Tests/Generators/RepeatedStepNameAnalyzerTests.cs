using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0158 reports a step, a sleep or a signal wait whose name is the same text on every pass of a loop, or of a lambda
/// handed to an iteration, and leaves alone a name with a hole, a name built at run time, a call that runs once, and a
/// call after which its loop never comes round again.
/// </summary>
public sealed class RepeatedStepNameAnalyzerTests
{
    [Theory]
    [InlineData("foreach (var item in items) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); }")]
    [InlineData("await foreach (var item in stream) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); }")]
    [InlineData("for (var i = 0; i < n; i++) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); }")]
    [InlineData("while (n-- > 0) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); }")]
    [InlineData("do { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); } while (n-- > 0);")]
    [InlineData("while (await ctx.RunStepAsync(\"more\", step => Task.FromResult(true))) { n++; }")]
    [InlineData("await Task.WhenAll(items.Select(item => ctx.RunStepAsync(\"send\", step => Task.CompletedTask)));")]
    [InlineData("await Task.WhenAll(items.Select(async item => await ctx.RunStepAsync($\"send\", step => Task.CompletedTask)));")]
    [InlineData("await Parallel.ForEachAsync(items, async (item, token) => await ctx.RunStepAsync(\"send\", step => Task.CompletedTask));")]
    [InlineData("items.ToList().ForEach(item => ctx.RunStepAsync(\"send\", step => Task.CompletedTask).Wait());")]
    [InlineData(
        "foreach (var item in items) { await ctx.RunStepAsync($\"order-{item}\", async step => await ctx.RunStepAsync(\"charge\", inner => Task.CompletedTask)); }"
    )]
    [InlineData("foreach (var item in items) { await ctx.RunDbStepAsync(\"save\", step => Task.CompletedTask); }")]
    public async Task A_fixed_name_that_runs_on_every_pass_is_reported(string body) => Assert.Single(await AnalyzeAsync(body));

    [Theory]
    [InlineData("await ctx.RunStepAsync(\"send\", step => Task.CompletedTask);")]
    [InlineData("foreach (var item in items) { await ctx.RunStepAsync($\"send-{item}\", step => Task.CompletedTask); }")]
    [InlineData("for (var i = 0; i < n; i++) { await ctx.RunStepAsync($\"send-{i}\", step => Task.CompletedTask); }")]
    [InlineData("foreach (var item in items) { await ctx.RunStepAsync(name, step => Task.CompletedTask); }")]
    [InlineData("await Task.WhenAll(items.Select(item => ctx.RunStepAsync($\"send-{item}\", step => Task.CompletedTask)));")]
    [InlineData("foreach (var item in await ctx.RunStepAsync(\"list\", step => Task.FromResult(items))) { n++; }")]
    [InlineData("for (var i = await ctx.RunStepAsync(\"first\", step => Task.FromResult(0)); i < n; i++) { n--; }")]
    [InlineData("await ctx.RunStepAsync(\"outer\", async step => await ctx.RunStepAsync(\"inner\", inner => Task.CompletedTask));")]
    [InlineData("await Task.Run(() => ctx.RunStepAsync(\"send\", step => Task.CompletedTask));")]
    [InlineData("foreach (var item in items) { await ctx.SetVariableAsync(\"last\", item); }")]
    [InlineData("foreach (var item in items) { async Task Once() => await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); n++; }")]
    [InlineData("foreach (var item in items) { await ctx.RunDbStepAsync($\"save-{item}\", step => Task.CompletedTask); }")]
    public async Task A_name_per_pass_or_a_step_that_runs_once_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    // The step that ends a loop of waits runs once: every path on from it returns, throws or breaks out of the loop.
    [Theory]
    [InlineData(
        "while (n-- > 0) { if (n == 3) { await Task.Yield(); continue; } await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); return; }"
    )]
    [InlineData(
        "foreach (var item in items) { if (item == name) { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); await Task.Yield(); return; } }"
    )]
    [InlineData("while (true) { await ctx.RunStepAsync(\"fail\", step => Task.CompletedTask); throw new InvalidOperationException(); }")]
    [InlineData(
        "foreach (var item in items) { if (item == name) { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); break; } }"
    )]
    [InlineData("while (n-- > 0) if (n == 1) { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); return; }")]
    [InlineData(
        "while (true) { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); if (n > 0) { return; } else { throw new InvalidOperationException(); } }"
    )]
    [InlineData("while (true) { try { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); return; } finally { n++; } }")]
    // A control call of the context never returns, awaited or not, with ConfigureAwait or without.
    [InlineData(
        "foreach (var item in items) { if (item == name) { await ctx.RunStepAsync(\"notify\", step => Task.CompletedTask); await ctx.FailAsync(\"bad\").ConfigureAwait(false); } }"
    )]
    [InlineData(
        "foreach (var item in items) { if (item == name) { await ctx.RunStepAsync(\"notify\", step => Task.CompletedTask); await ctx.FailAsync(\"bad\"); } }"
    )]
    [InlineData(
        "while (true) { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); n++; await ctx.RescheduleAsync(TimeSpan.FromMinutes(1)); n++; }"
    )]
    [InlineData(
        "while (true) { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); if (n > 0) { return; } await ctx.FailAsync(\"bad\"); }"
    )]
    [InlineData(
        "while (true) { switch (n) { case 1: await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); break; default: n++; continue; } return; }"
    )]
    [InlineData(
        "while (true) { foreach (var item in items) { if (item == name) { await ctx.RunStepAsync(\"close\", step => Task.CompletedTask); break; } } return; }"
    )]
    public async Task A_step_after_which_its_loop_never_comes_round_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    // A path that reaches the end of the body, a continue, or a break that leaves only an inner loop or a switch, starts the
    // pass that meets the step again; a lambda returns to its caller, not out of the loop.
    [Theory]
    [InlineData("while (n-- > 0) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); continue; }")]
    [InlineData("while (n-- > 0) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); if (n == 2) { return; } }")]
    [InlineData(
        "while (n-- > 0) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); if (n == 2) { await ctx.FailAsync(\"bad\"); } }"
    )]
    [InlineData(
        "while (n-- > 0) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); if (n == 2) { continue; } await ctx.FailAsync(\"bad\"); }"
    )]
    [InlineData("while (n-- > 0) { foreach (var item in items) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); break; } }")]
    [InlineData("while (n-- > 0) { switch (n) { case 1: await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); break; } }")]
    [InlineData(
        "while (n-- > 0) { switch (n) { case 1: { if (n > 0) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); if (name == items[0]) break; } return; } } }"
    )]
    [InlineData(
        "while (n-- > 0) { Func<Task> once = async () => { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); return; }; await once(); }"
    )]
    [InlineData(
        "await Task.WhenAll(items.Select(async item => { while (true) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); break; } }));"
    )]
    public async Task A_step_whose_loop_can_come_round_again_is_reported(string body) => Assert.Single(await AnalyzeAsync(body));

    [Fact]
    public async Task The_report_names_the_step_and_shows_a_name_per_pass()
    {
        var diagnostic = Assert.Single(
            await AnalyzeAsync("foreach (var item in items) { await ctx.RunStepAsync(\"send\", step => Task.CompletedTask); }")
        );
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        var message = diagnostic.GetMessage();
        Assert.Contains("\"send\"", message, StringComparison.Ordinal);
        Assert.Contains("$\"send-{item.Id}\"", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("while (n-- > 0) { await ctx.SleepAsync(\"wait\", TimeSpan.FromMinutes(1)); }")]
    [InlineData("for (var i = 0; i < n; i++) { await ctx.SleepUntilAsync(\"wait\", DateTimeOffset.UtcNow.AddMinutes(i)); }")]
    [InlineData("while (n-- > 0) { await ctx.WaitSignalAsync(\"update\"); }")]
    [InlineData("while (n-- > 0) { await ctx.WaitSignalAsync<int>(\"update\"); }")]
    [InlineData("while (n-- > 0) { _ = await ctx.WaitSignalAsync(\"update\", TimeSpan.FromMinutes(1)); }")]
    [InlineData("while (n-- > 0) { _ = await ctx.WaitSignalAsync<int>(\"update\", TimeSpan.FromMinutes(1)); }")]
    [InlineData("while (n-- > 0) { _ = await ctx.WaitSignalAsync(\"update\", DateTimeOffset.MaxValue); }")]
    [InlineData("while (n-- > 0) { _ = await ctx.WaitSignalAsync<int>(\"update\", DateTimeOffset.MaxValue); }")]
    [InlineData("while ((await ctx.WaitSignalAsync(\"stop\", TimeSpan.FromMinutes(1))).TimedOut) { n++; }")]
    [InlineData("await Task.WhenAll(items.Select(item => ctx.WaitSignalAsync(\"update\")));")]
    [InlineData(
        "while (true) { var answer = await ctx.WaitSignalAsync(\"update\", TimeSpan.FromMinutes(1)); if (answer.TimedOut) { continue; } return; }"
    )]
    public async Task A_sleep_or_a_signal_wait_of_one_name_is_reported(string body) => Assert.Single(await AnalyzeAsync(body));

    [Theory]
    [InlineData("await ctx.SleepAsync(\"wait\", TimeSpan.FromMinutes(1)); await ctx.WaitSignalAsync(\"update\");")]
    [InlineData("for (var pass = 0; pass < n; pass++) { await ctx.SleepAsync($\"wait-{pass}\", TimeSpan.FromMinutes(1)); }")]
    [InlineData(
        "for (var pass = 0; pass < n; pass++) { _ = await ctx.WaitSignalAsync<int>($\"update-{pass}\", TimeSpan.FromMinutes(1)); }"
    )]
    [InlineData("while (n-- > 0) { await ctx.SleepAsync(name, TimeSpan.FromMinutes(1)); await ctx.WaitSignalAsync(name); }")]
    [InlineData("while (n-- > 0) { if (n == 1) { await ctx.WaitSignalAsync(\"update\"); return; } }")]
    [InlineData("foreach (var item in items) { if (item == name) { await ctx.SleepAsync(\"wait\", TimeSpan.FromMinutes(1)); break; } }")]
    // A wait on a child names no string: the child it is handed is the name.
    [InlineData("foreach (var item in items) { _ = await ctx.WaitChildAsync(child); }")]
    public async Task A_wait_of_a_name_per_pass_or_that_runs_once_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    [Theory]
    [InlineData(
        "while (n-- > 0) { await ctx.SleepAsync(\"wait\", TimeSpan.FromMinutes(1)); }",
        "The sleep name \"wait\" is the same on every pass, and a sleep name names one timer of the job: the first pass sleeps and "
            + "every later pass returns at once. Put what tells the passes apart into the name, such as $\"wait-{pass}\"."
    )]
    [InlineData(
        "while (n-- > 0) { await ctx.WaitSignalAsync(\"update\"); }",
        "The signal name \"update\" is the same on every pass, and a signal keeps its first value while an expired wait stays expired: "
            + "every pass after the first gets the first pass's answer at once. Put what tells the passes apart into the name, such as "
            + "$\"update-{pass}\"."
    )]
    public async Task The_report_on_a_wait_says_what_later_passes_get(string body, string message) =>
        Assert.Equal(message, Assert.Single(await AnalyzeAsync(body)).GetMessage());

    private static async Task<Diagnostic[]> AnalyzeAsync(string body)
    {
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using System.Threading;
            using System.Threading.Tasks;
            using Acta;

            namespace AnalyzerTests;

            public static class Handler
            {
                public static async Task Run(
                    JobContext ctx,
                    string[] items,
                    IAsyncEnumerable<string> stream,
                    string name,
                    EnqueueJobResponse child,
                    int n,
                    CancellationToken ct
                )
                {
                    {{body}}
                }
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

        var diagnostics = await compilation.WithAnalyzers([new RepeatedStepNameAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0158")];
    }
}
