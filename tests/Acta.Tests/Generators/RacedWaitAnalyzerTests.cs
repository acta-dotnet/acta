using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0162 reports a durable wait handed to <c>Task.WhenAny</c>, written in the argument or put into the local task or
/// collection of tasks that is raced, and leaves alone every other task, every other way of combining waits, a wait
/// awaited where it is written, and a task it would have to follow.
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

    // How a loop over children is written: the waits go into a collection, and the collection or its elements are raced.
    [Theory]
    [InlineData(
        "var waits = new List<Task<JobOutcome>>(); foreach (var each in children) waits.Add(ctx.WaitChildAsync(each)); await Task.WhenAny(waits);",
        new[] { "waits" }
    )]
    [InlineData(
        "var waits = new List<Task<JobOutcome>>(); foreach (var each in children) waits.Add(ctx.WaitChildAsync(each)); await Task.WhenAny(waits[0], waits[1]);",
        new[] { "waits[0]", "waits[1]" }
    )]
    [InlineData(
        "var waits = new List<Task> { Task.Delay(1000, ct) }; waits.Insert(0, ctx.WaitSignalAsync(\"a\")); await Task.WhenAny(waits.ToArray());",
        new[] { "waits.ToArray()" }
    )]
    [InlineData(
        "var waits = new List<Task>(); waits.AddRange(children.Select(each => ctx.WaitChildAsync(each))); await Task.WhenAny(waits.Where(wait => !wait.IsCompleted));",
        new[] { "waits.Where(wait => !wait.IsCompleted)" }
    )]
    [InlineData("var tasks = children.Select(each => ctx.WaitChildAsync(each)).ToList(); await Task.WhenAny(tasks);", new[] { "tasks" })]
    [InlineData(
        "IEnumerable<Task> tasks = children.Select(each => { return ctx.WaitChildAsync(each); }); await Task.WhenAny(tasks);",
        new[] { "tasks" }
    )]
    [InlineData(
        "var waits = new List<Task> { ctx.WaitSignalAsync(\"a\"), Task.Delay(1000, ct) }; await Task.WhenAny(waits);",
        new[] { "waits" }
    )]
    [InlineData(
        "var waits = new Task[children.Count]; for (var i = 0; i < waits.Length; i++) waits[i] = ctx.WaitChildAsync(children[i]); await Task.WhenAny(waits); await Task.WhenAny(waits[0], waits[^1]);",
        new[] { "waits", "waits[0]", "waits[^1]" }
    )]
    [InlineData(
        "var waits = new List<Task> { Save() }; waits[0] = ctx.WaitSignalAsync(\"a\"); await Task.WhenAny(waits);",
        new[] { "waits" }
    )]
    // The race of a loop that keeps the list short stands before the wait it lists.
    [InlineData(
        "var running = new List<Task>(); foreach (var each in children) { if (running.Count == 4) running.Remove(await Task.WhenAny(running)); running.Add(ctx.WaitChildAsync(each)); }",
        new[] { "running" }
    )]
    // What is left of the waits is still waits.
    [InlineData(
        "var left = children.Select(each => ctx.WaitChildAsync(each)).ToList(); while (left.Count > 0) { var first = await Task.WhenAny(left); left = left.Where(wait => wait != first).ToList(); }",
        new[] { "left" }
    )]
    [InlineData(
        "Task approved; approved = ctx.WaitSignalAsync(\"approved\"); await Task.WhenAny(approved, Task.Delay(1000, ct));",
        new[] { "approved" }
    )]
    [InlineData(
        "Task next = Save(); if (ct.CanBeCanceled) next = ctx.WaitSignalAsync(\"a\"); await Task.WhenAny(next, Task.Delay(1000, ct));",
        new[] { "next" }
    )]
    [InlineData(
        "var all = Task.WhenAll(children.Select(each => ctx.WaitChildAsync(each))); await Task.WhenAny(all, Task.Delay(1000, ct));",
        new[] { "all" }
    )]
    // Waits kept in locals of their own, then listed.
    [InlineData(
        "var first = ctx.WaitChildAsync(children[0]); var second = ctx.WaitChildAsync(children[1]); var waits = new List<Task<JobOutcome>> { first, second }; await Task.WhenAny(waits);",
        new[] { "waits" }
    )]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); var waits = new List<Task> { Task.Delay(1000, ct) }; waits.Add(approved); await Task.WhenAny(waits);",
        new[] { "waits" }
    )]
    // An async lambda's task ends as the wait it awaits does.
    [InlineData(
        "var tasks = children.Select(async each => await ctx.WaitChildAsync(each)).ToList(); await Task.WhenAny(tasks);",
        new[] { "tasks" }
    )]
    public async Task A_local_that_a_wait_is_put_into_is_reported_where_it_is_raced(string body, string[] reported) =>
        Assert.Equal(reported, await ReportedAsync(body));

    [Theory]
    [InlineData(
        "await Task.WhenAny(children.Select(each => ctx.WaitChildAsync(each)));",
        new[] { "children.Select(each => ctx.WaitChildAsync(each))" }
    )]
    [InlineData(
        "await Task.WhenAny(children.Select(each => ctx.WaitChildAsync(each)).ToList());",
        new[] { "children.Select(each => ctx.WaitChildAsync(each)).ToList()" }
    )]
    public async Task A_projection_to_waits_written_in_the_race_is_reported(string body, string[] reported) =>
        Assert.Equal(reported, await ReportedAsync(body));

    // A wait awaited where it is written is its value, and the tasks made from the value are ordinary ones.
    [Theory]
    [InlineData(
        "var outcome = await ctx.WaitChildAsync(child); var calls = new List<Task> { Save() }; calls.Add(Post(outcome)); await Task.WhenAny(calls);"
    )]
    [InlineData(
        "var calls = new List<Task>(); foreach (var each in children) calls.Add(Post(await ctx.WaitChildAsync(each))); await Task.WhenAny(calls);"
    )]
    [InlineData(
        "var done = await Task.WhenAll(children.Select(each => ctx.WaitChildAsync(each))); await Task.WhenAny(done.Select(outcome => Post(outcome)));"
    )]
    [InlineData(
        "var calls = (await Task.WhenAll(children.Select(each => ctx.WaitChildAsync(each)))).Select(outcome => Post(outcome)).ToList(); await Task.WhenAny(calls);"
    )]
    [InlineData(
        "var waits = children.Select(each => ctx.WaitChildAsync(each)).ToList(); await Task.WhenAll(waits); await Task.WhenAny(Save(), Task.Delay(1000, ct));"
    )]
    [InlineData(
        "var waits = new List<Task> { ctx.WaitSignalAsync(\"a\") }; waits.Add(ctx.WaitSignalAsync(\"b\")); await Task.WhenAll(waits);"
    )]
    // The local is no task: what a call on it hands back is not the wait.
    [InlineData("var names = new Names(ctx.WaitSignalAsync(\"a\")); await Task.WhenAny(names.LoadAsync(), Task.Delay(1000, ct));")]
    public async Task A_race_of_ordinary_tasks_beside_durable_waits_is_quiet(string body) => Assert.Empty(await ReportedAsync(body));

    // A local given another task before the race, and a task that reaches it from outside the member's own statements.
    [Theory]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); approved = Task.CompletedTask; await Task.WhenAny(approved, Task.Delay(1000, ct));"
    )]
    [InlineData(
        "var waits = new List<Task> { ctx.WaitSignalAsync(\"a\") }; await Task.WhenAll(waits); waits = new List<Task> { Save() }; await Task.WhenAny(waits);"
    )]
    [InlineData(
        "var approved = ctx.WaitSignalAsync(\"approved\"); await approved; var calls = new List<Task> { Save() }; calls.Add(Save()); await Task.WhenAny(calls);"
    )]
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
                    EnqueueJobResponse child,
                    List<EnqueueJobResponse> children,
                    Task pending,
                    CancellationToken ct
                )
                {
                    {{body}}
                }

                private static Task Save() => Task.CompletedTask;

                private static Task Post(JobOutcome outcome) => Task.CompletedTask;

                private static Task Guarded(Task wait) => wait;
            }

            public sealed record Names(Task Source)
            {
                public Task LoadAsync() => Task.CompletedTask;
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
