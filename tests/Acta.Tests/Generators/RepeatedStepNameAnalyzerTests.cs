using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0158 reports a step whose name is the same text on every pass of a loop, or of a lambda handed to an iteration,
/// and leaves alone a name with a hole, a name built at run time, and a step that runs once.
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
    public async Task A_name_per_pass_or_a_step_that_runs_once_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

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
