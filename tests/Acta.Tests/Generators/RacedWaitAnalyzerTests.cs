using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0162 reports a durable wait handed to <c>Task.WhenAny</c>, written in the argument or held in a local declared
/// with it, and leaves alone every other task, every other way of combining waits, and a task it would have to follow.
/// </summary>
public sealed class RacedWaitAnalyzerTests
{
    [Theory]
    [InlineData(
        "await Task.WhenAny(ctx.WaitSignalAsync(\"approved\"), ctx.SleepAsync(\"deadline\", TimeSpan.FromHours(1)));",
        new[] { "ctx.SleepAsync(\"deadline\", TimeSpan.FromHours(1))", "ctx.WaitSignalAsync(\"approved\")" }
    )]
    // A wait raced against an ordinary delay parks the job all the same.
    [InlineData(
        "await Task.WhenAny(ctx.WaitSignalAsync<bool>(\"approved\"), Task.Delay(1000, ct));",
        new[] { "ctx.WaitSignalAsync<bool>(\"approved\")" }
    )]
    [InlineData(
        "await Task.WhenAny(ctx.WaitSignalAsync(\"a\"), ctx.WaitSignalAsync(\"b\"), ctx.SleepUntilAsync(\"c\", DateTimeOffset.MaxValue));",
        new[] { "ctx.SleepUntilAsync(\"c\", DateTimeOffset.MaxValue)", "ctx.WaitSignalAsync(\"a\")", "ctx.WaitSignalAsync(\"b\")" }
    )]
    [InlineData(
        "await Task.WhenAny(new[] { ctx.WaitSignalAsync(\"a\"), ctx.WaitSignalAsync(\"b\") });",
        new[] { "ctx.WaitSignalAsync(\"a\")", "ctx.WaitSignalAsync(\"b\")" }
    )]
    [InlineData(
        "await Task.WhenAny([ctx.WaitSignalAsync(\"a\"), ctx.WaitSignalAsync(\"b\")]);",
        new[] { "ctx.WaitSignalAsync(\"a\")", "ctx.WaitSignalAsync(\"b\")" }
    )]
    [InlineData("await Task.WhenAny(ctx.WaitChildAsync(child), Task.Delay(1000, ct));", new[] { "ctx.WaitChildAsync(child)" })]
    [InlineData(
        "await Task.WhenAny(ctx.CallChildAsync(\"label\", 1), ctx.WaitChildrenAsync(new[] { child }), ctx.MapAsync(\"batch\", new[] { 1 }, item => item, item => item));",
        new[]
        {
            "ctx.CallChildAsync(\"label\", 1)",
            "ctx.MapAsync(\"batch\", new[] { 1 }, item => item, item => item)",
            "ctx.WaitChildrenAsync(new[] { child })",
        }
    )]
    [InlineData(
        "await Task.WhenAny(ctx.WaitSignalAsync<bool>(\"a\"), ctx.WaitSignalAsync<bool>(\"b\"));",
        new[] { "ctx.WaitSignalAsync<bool>(\"a\")", "ctx.WaitSignalAsync<bool>(\"b\")" }
    )]
    [InlineData("await Task.WhenAny((ctx.WaitSignalAsync(\"a\")), Task.Delay(1000, ct));", new[] { "ctx.WaitSignalAsync(\"a\")" })]
    [InlineData(
        "await Task.WhenAny([.. new[] { ctx.WaitSignalAsync(\"a\") }, Task.Delay(1000, ct)]);",
        new[] { "ctx.WaitSignalAsync(\"a\")" }
    )]
    public async Task A_wait_written_in_the_race_is_reported_where_it_is_written(string body, string[] reported) =>
        Assert.Equal(reported, await ReportedAsync(body));

    [Theory]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); var deadline = ctx.SleepAsync(\"deadline\", TimeSpan.FromHours(1)); "
            + "if (await Task.WhenAny(approved, deadline) == deadline) { return; }",
        new[] { "approved", "deadline" }
    )]
    [InlineData(
        "Task approved = ctx.WaitSignalAsync<bool>(\"approved\"); await Task.WhenAny(approved, Task.Delay(1000, ct));",
        new[] { "approved" }
    )]
    [InlineData(
        "var waits = new[] { ctx.WaitSignalAsync(\"a\"), ctx.WaitSignalAsync(\"b\") }; await Task.WhenAny(waits);",
        new[] { "waits" }
    )]
    [InlineData(
        "var waits = new[] { ctx.WaitSignalAsync(\"a\") }; await Task.WhenAny([.. waits, Task.Delay(1000, ct)]);",
        new[] { "waits" }
    )]
    // A lambda races what its method declared.
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); Func<Task> race = () => Task.WhenAny(approved, Task.Delay(1000, ct)); await race();",
        new[] { "approved" }
    )]
    public async Task A_local_declared_with_a_wait_is_reported_where_it_is_raced(string body, string[] reported) =>
        Assert.Equal(reported, await ReportedAsync(body));

    [Theory]
    [InlineData("await Task.WhenAny(Task.Delay(1000, ct), Save());")]
    [InlineData("var saved = Save(); await Task.WhenAny(saved, Task.Delay(1000, ct));")]
    [InlineData("await Task.WhenAll(ctx.WaitSignalAsync(\"a\"), ctx.WaitSignalAsync(\"b\"));")]
    [InlineData("await Task.WhenAny(new Other().WaitSignalAsync(\"a\"), Task.Delay(1000, ct));")]
    [InlineData("await Other.WhenAny(ctx.WaitSignalAsync(\"a\"));")]
    [InlineData("await Task.WhenAny(ctx.RunStepAsync(\"charge\", step => Task.CompletedTask), Task.Delay(1000, ct));")]
    public async Task Another_task_another_combinator_or_a_namesake_is_quiet(string body) => Assert.Empty(await ReportedAsync(body));

    // No flow is followed, so a task that may be another by the time it is raced is left alone.
    [Theory]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); approved = Task.CompletedTask; await Task.WhenAny(approved, Task.Delay(1000, ct));"
    )]
    [InlineData("Task approved; approved = ctx.WaitSignalAsync(\"approved\"); await Task.WhenAny(approved, Task.Delay(1000, ct));")]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); (approved, _) = (Task.CompletedTask, 0); await Task.WhenAny(approved, Task.Delay(1000, ct));"
    )]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); Interlocked.Exchange(ref approved, Task.CompletedTask); await Task.WhenAny(approved, Task.Delay(1000, ct));"
    )]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); Action swap = () => approved = Task.CompletedTask; swap(); await Task.WhenAny(approved, Task.Delay(1000, ct));"
    )]
    [InlineData("await Task.WhenAny(pending, Task.Delay(1000, ct));")]
    [InlineData("await Task.WhenAny(Guarded(ctx.WaitSignalAsync(\"approved\")), Task.Delay(1000, ct));")]
    public async Task A_task_the_analyzer_would_have_to_follow_is_quiet(string body) => Assert.Empty(await ReportedAsync(body));

    [Fact]
    public async Task The_report_says_why_the_race_misleads_and_what_to_write()
    {
        var diagnostic = Assert.Single(await AnalyzeAsync("await Task.WhenAny(ctx.WaitSignalAsync(\"approved\"), Task.Delay(1000, ct));"));

        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        var message = diagnostic.GetMessage();
        Assert.StartsWith("Task.WhenAny is given a durable wait", message, StringComparison.Ordinal);
        Assert.Contains("says nothing about what happened first", message, StringComparison.Ordinal);
        Assert.Contains("WaitSignalAsync(name, timeout)", message, StringComparison.Ordinal);
    }

    private static async Task<string[]> ReportedAsync(string body) =>
        [
            .. (await AnalyzeAsync(body))
                .Select(d => d.Location.SourceTree!.ToString().Substring(d.Location.SourceSpan.Start, d.Location.SourceSpan.Length))
                .Order(StringComparer.Ordinal),
        ];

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
                public static async Task Run(JobContext ctx, EnqueueJobResponse child, Task pending, CancellationToken ct)
                {
                    {{body}}
                }

                private static Task Save() => Task.CompletedTask;

                private static Task Guarded(Task wait) => wait;
            }

            public sealed class Other
            {
                public Task WaitSignalAsync(string name) => Task.CompletedTask;

                public static Task WhenAny(params Task[] tasks) => Task.CompletedTask;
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

        var diagnostics = await compilation.WithAnalyzers([new RacedWaitAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        // An analyzer that threw is reported as AD0001, and a quiet case must not pass on it.
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0162")];
    }
}
