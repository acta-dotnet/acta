using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0152 reports a name a handler records that can never pass the name rule (a constant or an interpolation's
/// own text that violates <c>[a-z0-9][a-z0-9_-]*</c> without trailing <c>-</c> or <c>_</c>, or <c>sys</c>/<c>sys.</c>)
/// and leaves alone every name some run-time value could make valid.
/// </summary>
public sealed class DurableNameAnalyzerTests
{
    [Theory]
    [InlineData("await ctx.RunStepAsync($\"expire/{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.SetVariableAsync(\"stage..next\", 1);")]
    [InlineData("await ctx.WaitSignalAsync(\"-approval\");")]
    [InlineData("await ctx.WaitSignalAsync(\"_approval\");")]
    [InlineData("await ctx.SleepAsync(\"cool-down-\", TimeSpan.FromMinutes(1));")]
    [InlineData("await ctx.SleepAsync(\"cool_down_\", TimeSpan.FromMinutes(1));")]
    [InlineData("await ctx.SetVariableAsync(\"sys.progress\", 1);")]
    [InlineData("await ctx.RunStepAsync($\"plan._{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"plan.-{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"{id}.\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"_{n}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"{n}_\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunDbStepAsync($\"deduct/{id}\", step => Task.CompletedTask);")]
    public async Task A_name_that_can_never_be_valid_is_reported(string body) => Assert.Single(await AnalyzeAsync(body));

    [Theory]
    [InlineData("await ctx.RunStepAsync(\"charge-card\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"charge_card\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"Charge-Card\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"charge.1042\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"1042\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"step.4f2a9c00\", step => Task.CompletedTask);")]
    [InlineData("await ctx.SetVariableAsync(\"item.0\", 1);")]
    [InlineData("await ctx.SetVariableAsync(\"audit.job_019a4f3b\", 1);")]
    [InlineData("await ctx.WaitSignalAsync(\"9-approval\");")]
    [InlineData("await ctx.WaitSignalAsync(\"customer_42\");")]
    [InlineData("await ctx.RunStepAsync($\"apply.{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"plan.f{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"plan.1{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"invoice-{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(name, step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunWithLockAsync(\"ledger:acme/1\", () => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"apply-{n}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"apply.{n}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"{n}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"batch.n{n}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"shard.{n:x}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunDbStepAsync($\"deduct-{id}\", step => Task.CompletedTask);")]
    public async Task A_name_some_value_could_make_valid_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    [Fact]
    public async Task The_report_describes_the_problem_and_segment_grammar()
    {
        var diagnostic = Assert.Single(await AnalyzeAsync("await ctx.RunStepAsync(\"_approval\", step => Task.CompletedTask);"));
        var message = diagnostic.GetMessage();
        Assert.Contains("starts with '_'", message, StringComparison.Ordinal);
        Assert.Contains("[a-z0-9][a-z0-9_-]*", message, StringComparison.Ordinal);
    }

    private static async Task<Diagnostic[]> AnalyzeAsync(string body)
    {
        var source = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Acta;

            namespace AnalyzerTests;

            public static class Handler
            {
                public static async Task Run(JobContext ctx, string id, string name, int n, CancellationToken ct)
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

        var diagnostics = await compilation.WithAnalyzers([new DurableNameAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0152")];
    }
}
