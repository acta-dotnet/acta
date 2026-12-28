using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0161 reports a value that can change between executions where it is written into a name the handler records or
/// into the discriminator of a step's key, and leaves alone a value read anywhere else: in a local, in a lambda, in a
/// step's body, or back from a step or a variable that recorded it.
/// </summary>
public sealed class UnstableNameAnalyzerTests
{
    [Theory]
    [InlineData("await ctx.RunStepAsync($\"charge-{Guid.NewGuid()}\", step => Task.CompletedTask);", "Guid.NewGuid()")]
    [InlineData("await ctx.RunStepAsync($\"charge-{Guid.NewGuid():N}\", step => Task.CompletedTask);", "Guid.NewGuid()")]
    [InlineData("await ctx.RunStepAsync(\"charge-\" + Guid.NewGuid(), step => Task.CompletedTask);", "Guid.NewGuid()")]
    [InlineData("await ctx.RunStepAsync(string.Format(\"charge-{0}\", Guid.NewGuid()), step => Task.CompletedTask);", "Guid.NewGuid()")]
    [InlineData("await ctx.RunStepAsync(body: step => Task.CompletedTask, name: $\"charge-{Guid.NewGuid()}\");", "Guid.NewGuid()")]
    [InlineData("await ctx.RunStepAsync($\"charge-{Guid.CreateVersion7()}\", step => Task.CompletedTask);", "Guid.CreateVersion7()")]
    [InlineData("await ctx.RunStepAsync($\"report-{DateTime.UtcNow:yyyyMMdd}\", step => Task.CompletedTask);", "DateTime.UtcNow")]
    [InlineData("await ctx.RunStepAsync($\"report-{DateTime.Now.Ticks}\", step => Task.CompletedTask);", "DateTime.Now")]
    [InlineData("await ctx.RunStepAsync($\"report-{DateTime.Today:yyyyMMdd}\", step => Task.CompletedTask);", "DateTime.Today")]
    [InlineData("await ctx.RunStepAsync($\"report-{DateTimeOffset.Now:O}\", step => Task.CompletedTask);", "DateTimeOffset.Now")]
    [InlineData(
        "await ctx.RunStepAsync($\"report-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}\", step => Task.CompletedTask);",
        "DateTimeOffset.UtcNow"
    )]
    [InlineData("await ctx.RunStepAsync($\"report-{time.GetUtcNow():yyyyMMdd}\", step => Task.CompletedTask);", "time.GetUtcNow()")]
    [InlineData("await ctx.RunStepAsync($\"report-{time.GetLocalNow():yyyyMMdd}\", step => Task.CompletedTask);", "time.GetLocalNow()")]
    [InlineData("await ctx.RunStepAsync($\"tick-{time.GetTimestamp()}\", step => Task.CompletedTask);", "time.GetTimestamp()")]
    [InlineData(
        "await ctx.RunStepAsync($\"tick-{System.Diagnostics.Stopwatch.GetTimestamp()}\", step => Task.CompletedTask);",
        "System.Diagnostics.Stopwatch.GetTimestamp()"
    )]
    [InlineData("await ctx.RunStepAsync($\"tick-{Environment.TickCount}\", step => Task.CompletedTask);", "Environment.TickCount")]
    [InlineData("await ctx.RunStepAsync($\"tick-{Environment.TickCount64}\", step => Task.CompletedTask);", "Environment.TickCount64")]
    [InlineData("await ctx.RunStepAsync($\"pick-{Random.Shared.Next(10)}\", step => Task.CompletedTask);", "Random.Shared.Next(10)")]
    [InlineData("await ctx.RunStepAsync($\"pick-{new Random().Next()}\", step => Task.CompletedTask);", "new Random().Next()")]
    [InlineData(
        "await ctx.RunStepAsync($\"pick-{new Random(Environment.TickCount).Next()}\", step => Task.CompletedTask);",
        "Environment.TickCount"
    )]
    [InlineData(
        "await ctx.RunStepAsync($\"pick-{System.Security.Cryptography.RandomNumberGenerator.GetInt32(9)}\", step => Task.CompletedTask);",
        "System.Security.Cryptography.RandomNumberGenerator.GetInt32(9)"
    )]
    [InlineData("await ctx.RunStepAsync($\"try-{ctx.ExecutionNumber}\", step => Task.CompletedTask);", "ctx.ExecutionNumber")]
    [InlineData("await ctx.RunStepAsync($\"after-{ctx.FailureCount}\", step => Task.CompletedTask);", "ctx.FailureCount")]
    [InlineData("await ctx.RunStepAsync($\"on-{ctx.WorkerId}\", step => Task.CompletedTask);", "ctx.WorkerId")]
    [InlineData(
        "await ctx.RunStepAsync(ctx.ExecutionNumber == 1 ? \"first\" : \"again\", step => Task.CompletedTask);",
        "ctx.ExecutionNumber"
    )]
    [InlineData("await ctx.RunStepAsync(ctx.IsLastAttempt ? \"final\" : \"charge\", step => Task.CompletedTask);", "ctx.IsLastAttempt")]
    [InlineData("await ctx.RunStepAsync(ctx.IsOverdue ? \"late\" : \"charge\", step => Task.CompletedTask);", "ctx.IsOverdue")]
    [InlineData("await ctx.RunStepAsync($\"left-{ctx.TimeUntilDeadline}\", step => Task.CompletedTask);", "ctx.TimeUntilDeadline")]
    [InlineData("await ctx.RunDbStepAsync($\"save-{Guid.NewGuid()}\", step => Task.CompletedTask);", "Guid.NewGuid()")]
    [InlineData("await ctx.SetVariableAsync($\"seen-{Guid.NewGuid()}\", 1);", "Guid.NewGuid()")]
    [InlineData("await ctx.WaitSignalAsync($\"approved-{Guid.NewGuid()}\");", "Guid.NewGuid()")]
    [InlineData("await ctx.SleepAsync($\"cooldown-{DateTime.UtcNow.Ticks}\", TimeSpan.FromMinutes(1));", "DateTime.UtcNow")]
    [InlineData("await ctx.EnqueueChildAsync($\"notify-{Guid.NewGuid()}\", name);", "Guid.NewGuid()")]
    [InlineData("await ctx.MapAsync($\"batch-{Guid.NewGuid()}\", new[] { 1 }, item => item, item => item);", "Guid.NewGuid()")]
    // A default is not recorded, so a new one is read on every execution that finds no variable.
    [InlineData("await ctx.WaitSignalAsync($\"approve-{await ctx.GetVariableOrDefaultAsync(\"id\", Guid.NewGuid())}\");", "Guid.NewGuid()")]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor(Guid.NewGuid().ToString())));", "Guid.NewGuid()")]
    [InlineData(
        "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor($\"try-{ctx.ExecutionNumber}\")));",
        "ctx.ExecutionNumber"
    )]
    [InlineData("await ctx.RunDbStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor($\"{DateTime.UtcNow:O}\")));", "DateTime.UtcNow")]
    public async Task A_value_that_changes_between_executions_is_reported_where_it_is_read(string body, string read)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(body));
        var source = await diagnostic.Location.SourceTree!.GetTextAsync(TestContext.Current.CancellationToken);
        Assert.Equal(read, source.ToString(diagnostic.Location.SourceSpan));
    }

    // What a step or a variable recorded is read back the same by a later execution, so a new value kept that way is a
    // sound part of a name. The factory's lambda is what keeps the second and the last of these quiet.
    [Theory]
    [InlineData(
        "var id = await ctx.GetOrSetVariableAsync(\"id\", () => Guid.NewGuid()); await ctx.RunStepAsync($\"charge-{id}\", step => Task.CompletedTask);"
    )]
    [InlineData(
        "await ctx.RunStepAsync($\"charge-{await ctx.GetOrSetVariableAsync(\"id\", () => Guid.NewGuid())}\", step => Task.CompletedTask);"
    )]
    [InlineData(
        "var day = await ctx.RunStepAsync(\"stamp\", step => Task.FromResult(DateTime.UtcNow)); await ctx.RunStepAsync($\"report-{day:yyyyMMdd}\", step => Task.CompletedTask);"
    )]
    [InlineData("await ctx.WaitSignalAsync(Label(() => Guid.NewGuid()));")]
    public async Task A_new_value_a_step_or_a_variable_recorded_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    // A local is not followed, and what a body does with a new value is the body's own business.
    [Theory]
    [InlineData("var id = Guid.NewGuid(); await ctx.RunStepAsync($\"charge-{id}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"stamp\", step => Save(Guid.NewGuid(), DateTime.UtcNow));")]
    [InlineData("await ctx.RunStepAsync($\"charge.f{ctx.FiringId:N}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"lock-{ctx.JobRef.Bare}-{ctx.JobId}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync($\"send-{name}\", step => Task.CompletedTask);")]
    [InlineData("await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor(name)));")]
    [InlineData("await Save(Guid.NewGuid(), DateTime.UtcNow);")]
    [InlineData("await Log(name: $\"run-{Guid.NewGuid()}\");")]
    [InlineData("await Pay(new Other().IdempotencyKeyFor(Guid.NewGuid().ToString()));")]
    public async Task A_new_value_outside_a_name_or_a_stable_one_inside_it_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    // The member is named and not read, the throw gives the name no text, and a generator made with a seed draws the
    // same numbers on every execution.
    [Theory]
    [InlineData("await ctx.SetVariableAsync(nameof(ctx.WorkerId), ctx.WorkerId);")]
    [InlineData("await ctx.WaitSignalAsync($\"read-{nameof(DateTime.UtcNow)}\");")]
    [InlineData("await ctx.WaitSignalAsync(name ?? throw new InvalidOperationException($\"Worker {ctx.WorkerId} has no name.\"));")]
    [InlineData("await ctx.WaitSignalAsync($\"shard-{new Random(42).Next(16)}\");")]
    [InlineData("await ctx.WaitSignalAsync($\"shard-{new Random((int)ctx.JobId).Next(16)}\");")]
    public async Task A_name_that_only_looks_as_if_it_changes_is_quiet(string body) => Assert.Empty(await AnalyzeAsync(body));

    [Fact]
    public async Task Each_read_in_one_name_is_reported()
    {
        var diagnostics = await AnalyzeAsync(
            "await ctx.RunStepAsync($\"try-{ctx.ExecutionNumber}-{Guid.NewGuid()}\", step => Task.CompletedTask);"
        );

        Assert.Equal(
            ["ctx.ExecutionNumber", "Guid.NewGuid()"],
            diagnostics
                .Select(d => d.Location.SourceTree!.ToString().Substring(d.Location.SourceSpan.Start, d.Location.SourceSpan.Length))
                .Order()
        );
    }

    [Fact]
    public async Task The_report_on_a_name_says_what_a_later_execution_misses_and_what_to_use()
    {
        var diagnostic = Assert.Single(
            await AnalyzeAsync("await ctx.RunStepAsync($\"charge-{Guid.NewGuid()}\", step => Task.CompletedTask);")
        );
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        var message = diagnostic.GetMessage();
        Assert.StartsWith(
            "Guid.NewGuid() can change from one execution of the job to the next, and this name with it",
            message,
            StringComparison.Ordinal
        );
        Assert.Contains("ctx.FiringId in a scheduled job", message, StringComparison.Ordinal);
        Assert.Contains("GetOrSetVariableAsync", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_report_on_a_discriminator_speaks_of_the_key()
    {
        var body = "await ctx.RunStepAsync(\"charge\", step => Pay(step.IdempotencyKeyFor(Guid.NewGuid().ToString())));";
        var message = Assert.Single(await AnalyzeAsync(body)).GetMessage();
        Assert.Contains("and this idempotency key with it", message, StringComparison.Ordinal);
        Assert.EndsWith("a fixed label for each effect of the body, or a value from the job's input.", message, StringComparison.Ordinal);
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
                public static async Task Run(JobContext ctx, string name, TimeProvider time, CancellationToken ct)
                {
                    {{body}}
                }

                private static Task Pay(string key) => Task.CompletedTask;

                private static Task Save(Guid id, DateTime at) => Task.CompletedTask;

                private static Task Log(string name) => Task.CompletedTask;

                private static string Label(Func<Guid> id) => "approved";
            }

            public sealed class Other
            {
                public string IdempotencyKeyFor(string discriminator) => discriminator;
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

        var diagnostics = await compilation.WithAnalyzers([new UnstableNameAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        // An analyzer that threw is reported as AD0001, and a quiet case must not pass on it.
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0161")];
    }
}
