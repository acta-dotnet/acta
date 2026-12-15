using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0157 reports expression statements that discard a <c>SignalWaitOutcome</c>, <c>JobOutcome</c>,
/// <c>ChildrenWaitOutcome</c>, or <c>MapOutcome</c> (awaited or unawaited), while leaving intentional <c>_ = ...</c>
/// discards, escalation helpers, and assignments quiet.
/// </summary>
public sealed class DiscardedOutcomeAnalyzerTests
{
    [Theory]
    [InlineData("await ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7));")]
    [InlineData("await ctx.WaitSignalAsync<int>(\"count\", TimeSpan.FromDays(7));")]
    [InlineData("await ctx.WaitSignalAsync(\"approved\", DateTimeOffset.UtcNow);")]
    [InlineData("await ctx.WaitSignalAsync<int>(\"count\", DateTimeOffset.UtcNow);")]
    [InlineData("await ctx.WaitChildAsync(child);")]
    [InlineData("await ctx.WaitChildAsync(typedChild);")]
    [InlineData("await ctx.CallChildAsync(\"ship\", new Probe());")]
    [InlineData("await ctx.CallChildAsync(\"ship\", typedCall);")]
    [InlineData("await ctx.WaitChildrenAsync([child]);")]
    [InlineData("await ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => new Probe());")]
    [InlineData("await ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => typedCall);")]
    [InlineData("await jobs.WaitAsync(jobRef);")]
    [InlineData("await jobs.WaitAsync<int>(jobRef);")]
    [InlineData("await jobs.CallAsync(new Probe());")]
    [InlineData("await jobs.CallAsync(typedCall);")]
    [InlineData("await handle.WaitAsync();")]
    [InlineData("await typedHandle.WaitAsync();")]
    [InlineData("await ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7)).ConfigureAwait(false);")]
    [InlineData("await ValueTaskOutcomeAsync(ctx, child);")]
    [InlineData("ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7));")]
    [InlineData("ctx.WaitSignalAsync<int>(\"count\", TimeSpan.FromDays(7));")]
    [InlineData("ctx.WaitChildrenAsync([child]);")]
    [InlineData("ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => new Probe());")]
    [InlineData("ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => typedCall);")]
    [InlineData("jobs.WaitAsync(jobRef);")]
    [InlineData("jobs.CallAsync(typedCall);")]
    [InlineData("ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7)).ConfigureAwait(false);")]
    [InlineData("ValueTaskOutcomeAsync(ctx, child);")]
    public async Task A_discarded_outcome_statement_is_reported(string body)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(body));
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
    }

    [Theory]
    [InlineData("_ = await ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7));")]
    [InlineData("_ = await ctx.WaitSignalAsync<int>(\"count\", TimeSpan.FromDays(7));")]
    [InlineData("_ = await jobs.WaitAsync(jobRef);")]
    [InlineData("_ = await ctx.WaitChildrenAsync([child]);")]
    [InlineData("_ = await ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => new Probe());")]
    [InlineData("_ = ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7));")]
    [InlineData("(await ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7))).ThrowIfTimedOut();")]
    [InlineData("(await ctx.WaitSignalAsync<int>(\"count\", TimeSpan.FromDays(7))).ValueOrThrow();")]
    [InlineData("(await ctx.WaitChildAsync(child)).ThrowIfFailed();")]
    [InlineData("(await ctx.CallChildAsync(\"ship\", typedCall)).ValueOrThrow();")]
    [InlineData("(await ctx.WaitChildrenAsync([child])).ThrowIfAnyFailed();")]
    [InlineData("(await ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => new Probe())).ThrowIfAnyFailed();")]
    [InlineData("(await ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => typedCall)).ThrowIfAnyFailed();")]
    [InlineData("(await jobs.WaitAsync(jobRef)).ThrowIfFailed();")]
    [InlineData("(await typedHandle.WaitAsync()).ValueOrThrow();")]
    [InlineData("var o = await ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7)); _ = o.TimedOut;")]
    [InlineData("var r = await jobs.CallAsync(typedCall); _ = r.Succeeded;")]
    [InlineData("await ctx.WaitSignalAsync(\"approved\");")]
    [InlineData("await ctx.WaitSignalAsync<int>(\"count\");")]
    [InlineData("await ctx.SleepAsync(\"nap\", TimeSpan.FromMinutes(1));")]
    public async Task Checked_assigned_or_explicitly_discarded_calls_are_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    [Fact]
    public async Task An_expression_bodied_async_method_and_returning_method_behave_accurately()
    {
        const string extra = """
            public static class Extra
            {
                public static async Task ArrowDiscarded(JobContext ctx) =>
                    await ctx.WaitSignalAsync("approved", TimeSpan.FromDays(7));

                public static async Task<ChildrenWaitOutcome> Returned(JobContext ctx, EnqueueJobResponse child) =>
                    await ctx.WaitChildrenAsync([child]);
            }
            """;

        var diagnostic = Assert.Single(await AnalyzeAsync("await Task.CompletedTask;", members: extra));
        Assert.Contains("SignalWaitOutcome", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("await ctx.WaitSignalAsync(\"approved\", TimeSpan.FromDays(7));", "SignalWaitOutcome", ".ThrowIfTimedOut()")]
    [InlineData("await ctx.WaitSignalAsync<int>(\"count\", TimeSpan.FromDays(7));", "SignalWaitOutcome<T>", ".ValueOrThrow()")]
    [InlineData("await jobs.WaitAsync(jobRef);", "JobOutcome", ".ThrowIfFailed()")]
    [InlineData("await jobs.CallAsync(typedCall);", "JobOutcome<TResult>", ".ValueOrThrow()")]
    [InlineData("await ctx.WaitChildrenAsync([child]);", "ChildrenWaitOutcome", ".ThrowIfAnyFailed()")]
    [InlineData("await ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => new Probe());", "MapOutcome<TKey>", ".ThrowIfAnyFailed()")]
    [InlineData("await ctx.MapAsync(\"grp\", new[] { 1 }, i => i, i => typedCall);", "MapOutcome<TKey, TResult>", ".ThrowIfAnyFailed()")]
    public async Task The_report_names_the_outcome_type_and_escalation_helper(string body, string outcomeType, string helper)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(body));
        var message = diagnostic.GetMessage();
        Assert.Contains(outcomeType, message, StringComparison.Ordinal);
        Assert.Contains(helper, message, StringComparison.Ordinal);
        Assert.Contains("_ = ...", message, StringComparison.Ordinal);
    }

    private static async Task<Diagnostic[]> AnalyzeAsync(string body, string members = "")
    {
        var source = $$"""
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Acta;

            namespace AnalyzerTests;

            public sealed record Probe;

            public static class Handler
            {
                public static async Task Run(
                    JobContext ctx,
                    IJobs jobs,
                    JobRef jobRef,
                    JobHandle handle,
                    JobHandle<int> typedHandle,
                    EnqueueJobResponse child,
                    ChildJobHandle<int> typedChild,
                    JobCall<Probe, int> typedCall,
                    CancellationToken ct
                )
                {
                    {{body}}
                }

                private static ValueTask<JobOutcome> ValueTaskOutcomeAsync(JobContext ctx, EnqueueJobResponse child) =>
                    new(ctx.WaitChildAsync(child));
            }

            {{members}}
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

        var diagnostics = await compilation.WithAnalyzers([new DiscardedOutcomeAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0157")];
    }
}
