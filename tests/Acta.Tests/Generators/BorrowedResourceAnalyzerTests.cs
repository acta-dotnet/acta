using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// ACTA0164 on a body that puts what a step answers under a <c>using</c>: the step disposes it, and a dispose
/// by the body fails the step.
/// </summary>
public sealed class BorrowedResourceAnalyzerTests
{
    [Theory]
    [InlineData("await using var transaction = await step.GetDbTransactionAsync();", "step.GetDbTransactionAsync")]
    [InlineData("await using var connection = await step.GetDbConnectionAsync();", "step.GetDbConnectionAsync")]
    [InlineData(
        "await using var c = await step.GetDbConnectionAsync().WaitAsync(default(System.Threading.CancellationToken)).ConfigureAwait(false);",
        "step.GetDbConnectionAsync"
    )]
    [InlineData(
        "var c = await step.GetDbConnectionAsync(); var d=c; var e=d; var f=e; var g=f; var h=g; var i=h; var j=i; await using(j) {}",
        "step.GetDbConnectionAsync"
    )]
    [InlineData("using var connection = await step.GetDbConnectionAsync();", "step.GetDbConnectionAsync")]
    [InlineData("await using (var transaction = await step.GetDbTransactionAsync()) { }", "step.GetDbTransactionAsync")]
    [InlineData("await using (await step.GetDbTransactionAsync()) { }", "step.GetDbTransactionAsync")]
    [InlineData("await using var shop = await step.GetDbContextAsync<Shop>();", "step.GetDbContextAsync")]
    [InlineData("await using var shop = await step.GetDbContextAsync<Shop>().ConfigureAwait(false);", "step.GetDbContextAsync")]
    [InlineData("var connection = await step.GetDbConnectionAsync(); await using (connection) { }", "step.GetDbConnectionAsync")]
    public async Task A_using_on_what_the_step_answers_is_reported(string line, string ask)
    {
        var error = Assert.Single(await AnalyzeAsync(line));

        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
        Assert.Equal(
            $"The step disposes what {ask} answers, once it has committed. A using here disposes it first and fails the step: "
                + "remove the using.",
            error.GetMessage()
        );
    }

    [Theory]
    [InlineData("var transaction = await step.GetDbTransactionAsync();")]
    [InlineData("var connection = await step.GetDbConnectionAsync(); await using var command = connection.CreateCommand();")]
    [InlineData("var c = await step.GetDbConnectionAsync(); c = new Microsoft.Data.Sqlite.SqliteConnection(); await using(c) {}")]
    [InlineData(
        "var c = await step.GetDbConnectionAsync(); if(DateTime.Now.Ticks != 0) c = new Microsoft.Data.Sqlite.SqliteConnection(); await using(c) {}"
    )]
    [InlineData("await using var shop = await Namesake.GetDbContextAsync<Shop>(step);")]
    [InlineData("await using var other = await new Other().GetDbTransactionAsync();")]
    [InlineData("using var pending = step.GetDbConnectionAsync(); var connection = await pending;")]
    public async Task What_the_body_owns_and_what_it_takes_without_a_using_are_quiet(string line) => Assert.Empty(await AnalyzeAsync(line));

    [Fact]
    public void A_prepared_request_plus_options_gives_the_correction_at_the_call()
    {
        var compilation = Compile("await step.EnqueueAsync(new EnqueueJobRequest(\"orders\",\"send\"),o=>o.IdempotencyKey(\"key\"));");
        var error = Assert.Single(compilation.GetDiagnostics(TestContext.Current.CancellationToken), d =>
            d.Severity == DiagnosticSeverity.Error
        );
        Assert.Equal("CS0619", error.Id);
        Assert.Contains("request with", error.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("await step.EnqueueAsync(1, async o => o.IdempotencyKey(await Task.FromResult(\"k\")));", 1)]
    [InlineData("await step.EnqueueAsync(1,o=>o.IdempotencyKey(\"k\"));", 0)]
    [InlineData(
        "async void Configure(JobEnqueueOptionsBuilder o) => o.IdempotencyKey(await Task.FromResult(\"k\")); await step.EnqueueAsync(1,Configure);",
        1
    )]
    public async Task Options_are_ready_before_the_enqueue(string line, int count)
    {
        var compilation = Compile(line);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var errors = await compilation
            .WithAnalyzers([new AsyncEnqueueOptionsAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(count, errors.Length);
        Assert.All(errors, d => Assert.Equal("ACTA0165", d.Id));
    }

    private static CSharpCompilation Compile(string line)
    {
        var source = $$"""
            #nullable enable
            using System;
            using System.Data.Common;
            using System.Threading.Tasks;
            using Acta;
            using Acta.EntityFrameworkCore;

            namespace AnalyzerTests;

            public sealed class Shop : Microsoft.EntityFrameworkCore.DbContext { }

            public static class Namesake
            {
                public static Task<T> GetDbContextAsync<T>(StepContext step) => throw new NotSupportedException();
            }

            public sealed class Other
            {
                public Task<DbTransaction> GetDbTransactionAsync() => throw new NotSupportedException();
            }

            public static class Handler
            {
                public static Task Run(JobContext ctx) => ctx.RunStepAsync("save", async step =>
                {
                    {{line}}
                });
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
        return compilation;
    }

    private static async Task<Diagnostic[]> AnalyzeAsync(string line)
    {
        var compilation = Compile(line);
        Assert.Empty(
            compilation
                .GetDiagnostics(TestContext.Current.CancellationToken)
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
        );

        var diagnostics = await compilation
            .WithAnalyzers([new BorrowedResourceAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
        // An analyzer that threw is reported as AD0001, and a quiet case must not pass on it.
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0164")];
    }
}
