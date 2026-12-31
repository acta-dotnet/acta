using Acta.Generators;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>ACTA0163 checks stored types, including array elements and generic arguments.</summary>
public sealed class StoredObjectAnalyzerTests
{
    [Theory]
    [InlineData("ctx.RunStepAsync<object>(\"load\", () => LoadAsync())")]
    [InlineData("ctx.RunStepAsync<object>(\"load\", step => LoadAsync())")]
    [InlineData("ctx.RunStepAsync<object>(\"load\", async () => await LoadOrderAsync())")]
    [InlineData("ctx.RunStepAsync<object?>(\"load\", () => LoadOrNothingAsync())")]
    [InlineData("ctx.RunStepAsync<dynamic>(\"load\", () => LoadDynamicAsync())")]
    [InlineData("ctx.GetOrSetVariableAsync<object>(\"order\", () => new Order(1))")]
    [InlineData("ctx.GetOrSetVariableAsync<object>(\"order\", () => LoadAsync())")]
    [InlineData("ctx.GetOrSetVariableAsync<dynamic>(\"order\", () => new Order(1))")]
    public async Task A_stored_type_written_as_object_is_reported(string call) => Assert.Equal(call, await ReportedAsync(call));

    [Theory]
    [InlineData("ctx.RunStepAsync(\"load\", () => LoadAsync())")]
    [InlineData("ctx.RunStepAsync(\"load\", step => LoadAsync())")]
    [InlineData("ctx.RunStepAsync(\"load\", LoadAsync)")]
    [InlineData("ctx.RunStepAsync(\"load\", () => LoadOrNothingAsync())")]
    [InlineData("ctx.RunStepAsync(\"load\", () => LoadDynamicAsync())")]
    [InlineData("ctx.GetOrSetVariableAsync(\"order\", () => (object)new Order(1))")]
    [InlineData("ctx.GetOrSetVariableAsync(\"order\", () => LoadAsync())")]
    [InlineData("ctx.RunStepAsync(\"load\", () => Task.FromResult(new Dictionary<string, object>()))")]
    [InlineData("ctx.RunStepAsync(\"load\", () => Task.FromResult(new List<object>()))")]
    [InlineData("ctx.GetOrSetVariableAsync(\"order\", () => new Dictionary<string, object>())")]
    public async Task A_stored_type_inferred_as_object_is_reported(string call) => Assert.Equal(call, await ReportedAsync(call));

    [Theory]
    [InlineData("ctx.RunStepAsync(\"number\", () => Task.FromResult((1L, \"INV-7\")))")]
    [InlineData("ctx.RunStepAsync<(long Id, string Number)>(\"number\", () => Task.FromResult((1L, \"INV-7\")))")]
    [InlineData("ctx.RunStepAsync<(long, string)?>(\"number\", () => Task.FromResult<(long, string)?>(null))")]
    [InlineData("ctx.RunStepAsync(\"number\", step => Task.FromResult((1L, \"INV-7\")))")]
    [InlineData("ctx.GetOrSetVariableAsync(\"number\", () => (1L, \"INV-7\"))")]
    public async Task A_stored_tuple_is_reported(string call) => Assert.Equal(call, await ReportedAsync(call));

    [Theory]
    [InlineData("ctx.RunStepAsync(\"number\", () => Task.FromResult(new Order(1)))")]
    [InlineData("ctx.RunStepAsync(\"number\", () => Task.FromResult(Tuple.Create(1L, \"INV-7\")))")]
    public async Task A_record_and_a_reference_tuple_are_quiet(string call) => Assert.Null(await ReportedAsync(call));

    [Theory]
    [InlineData("ctx.RunStepAsync(\"rows\", () => Task.FromResult(new List<(long, string)>()))")]
    [InlineData("ctx.RunStepAsync(\"rows\", () => Task.FromResult(new (long, string)[0]))")]
    [InlineData("ctx.RunStepAsync(\"rows\", step => Task.FromResult(new Dictionary<string, (long, string)>()))")]
    [InlineData("ctx.GetOrSetVariableAsync(\"rows\", () => new List<(long, string)?>())")]
    public async Task A_stored_type_written_with_a_tuple_is_reported(string call) => Assert.Equal(call, await ReportedAsync(call));

    [Fact]
    public async Task A_lone_enqueue_as_a_steps_body_is_told_to_enqueue_with_the_step() =>
        Assert.EndsWith(
            "Enqueue with step.EnqueueAsync.",
            Assert.Single(await AnalyzeAsync("ctx.RunStepAsync(\"plan\", step => jobs.EnqueueAsync(new Order(1)))")).GetMessage(),
            StringComparison.Ordinal
        );

    [Theory]
    [InlineData("ctx.RunStepAsync(\"plan\", step => jobs.EnqueueAsync(new Order(1)))")]
    [InlineData("ctx.RunStepAsync(\"plan\", () => jobs.EnqueueAsync(new Order(1)))")]
    [InlineData("ctx.RunStepAsync(\"plan\", step => EnqueueTypedAsync(jobs))")]
    [InlineData("ctx.RunStepAsync<JobHandle?>(\"plan\", async step => await jobs.EnqueueAsync(new Order(1)))")]
    [InlineData("ctx.GetOrSetVariableAsync(\"plan\", () => jobs.EnqueueAsync(new Order(1)))")]
    [InlineData("ctx.RunStepAsync(\"plan\", () => Task.FromResult(new List<JobHandle>()))")]
    [InlineData("ctx.RunStepAsync(\"plan\", () => Task.WhenAll(jobs.EnqueueAsync(new Order(1)),jobs.EnqueueAsync(new Order(2))))")]
    [InlineData("ctx.RunStepAsync(\"plan\", () => Task.FromResult(new List<Acta.EntityFrameworkCore.StagedJob>()))")]
    public async Task A_stored_job_handle_is_reported(string call) => Assert.Equal(call, await ReportedAsync(call));

    [Theory]
    [InlineData("ctx.RunStepAsync(\"plan\", async step => { await jobs.EnqueueAsync(new Order(1)); })")]
    [InlineData("ctx.RunStepAsync(\"plan\", async step => (await jobs.EnqueueAsync(new Order(1))).JobRef)")]
    [InlineData("ctx.GetOrSetVariableAsync(\"plan\", async () => (await jobs.EnqueueAsync(new Order(1))).JobRef)")]
    public async Task An_enqueue_that_stores_no_handle_is_quiet(string call) => Assert.Null(await ReportedAsync(call));

    /// <summary>The premise of the rule and of what its error recommends.</summary>
    [Fact]
    public void A_handle_is_written_and_not_read_back_and_its_ref_is()
    {
        var json = JsonJobPayloadSerializer.Default;
        var handle = new JobHandle(new FakeJobs(), 42, FakeJobs.FoundJobRef, EnqueueJobAction.Inserted);
        var typed = new JobHandle<int>(new FakeJobs(), 42, FakeJobs.FoundJobRef, EnqueueJobAction.Inserted);

        var written = json.Serialize(handle);
        var writtenTyped = json.Serialize(typed);

        Assert.Throws<InvalidOperationException>(() => json.Deserialize<JobHandle>(written));
        Assert.Throws<InvalidOperationException>(() => json.Deserialize<JobHandle<int>>(writtenTyped));
        Assert.Equal(handle.JobRef, json.Deserialize<JobRef>(json.Serialize(handle.JobRef)));
    }

    [Theory]
    [InlineData("ctx.RunStepAsync(\"load\", () => LoadOrderAsync())")]
    [InlineData("ctx.RunStepAsync<JsonElement>(\"load\", () => Task.FromResult(default(JsonElement)))")]
    [InlineData("ctx.RunStepAsync(\"load\", () => Task.FromResult(new Envelope(1)))")]
    [InlineData("ctx.RunStepAsync(\"load\", step => LoadOrderAsync())")]
    [InlineData("ctx.GetOrSetVariableAsync(\"order\", () => new Order(1))")]
    [InlineData("ctx.GetOrSetVariableAsync(\"order\", () => LoadOrderAsync())")]
    [InlineData("ctx.GetOrSetVariableAsync<JsonElement>(\"order\", () => default(JsonElement))")]
    public async Task Another_type_is_quiet_even_when_it_holds_an_object(string call) => Assert.Null(await ReportedAsync(call));

    [Theory]
    // A step without a result stores none.
    [InlineData("ctx.RunStepAsync(\"send\", () => Task.CompletedTask)")]
    [InlineData("ctx.RunStepAsync(\"send\", async () => { await LoadAsync(); })")]
    [InlineData("ctx.RunStepAsync(\"send\", step => Task.CompletedTask)")]
    // The type a generic helper is called with is not known where it calls the step.
    [InlineData("KeepAsync<object>(ctx, () => LoadAsync())")]
    [InlineData("new Other().RunStepAsync<object>(\"load\", () => LoadAsync())")]
    [InlineData("new Other().GetOrSetVariableAsync<object>(\"order\", () => LoadAsync())")]
    public async Task A_step_without_a_result_a_type_parameter_or_a_namesake_is_quiet(string call) =>
        Assert.Null(await ReportedAsync(call));

    /// <summary>A read decodes the stored payload on every run, so what it gives never turns into something else.</summary>
    [Fact]
    public async Task A_read_declared_as_object_is_quiet() => Assert.Null(await ReportedAsync("ctx.GetVariableAsync<object>(\"order\")"));

    /// <summary>A host whose own serializer restores the object switches the rule off where that holds.</summary>
    [Fact]
    public async Task A_call_under_a_pragma_is_quiet() =>
        Assert.Null(await ReportedAsync("\n#pragma warning disable ACTA0163\nctx.RunStepAsync<object>(\"load\", () => LoadAsync())"));

    [Theory]
    [InlineData(
        "ctx.RunStepAsync<object>(\"load\", () => LoadAsync())",
        "This step's result is declared as object.",
        "After a retry or a wait the same call returns what is read from the stored JSON, by default a JsonElement"
    )]
    [InlineData(
        "ctx.RunStepAsync<dynamic>(\"load\", step => LoadDynamicAsync())",
        "This step's result is declared as dynamic.",
        "by default a JsonElement"
    )]
    [InlineData(
        "ctx.GetOrSetVariableAsync<object>(\"order\", () => LoadAsync())",
        "This variable is declared as object.",
        "always read back from the stored JSON, by default as a JsonElement"
    )]
    public async Task The_error_says_what_comes_back_and_what_to_declare(string call, string claim, string comesBack)
    {
        var diagnostic = Assert.Single(await AnalyzeAsync(call));

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        var message = diagnostic.GetMessage();
        Assert.StartsWith(claim, message, StringComparison.Ordinal);
        Assert.Contains(comesBack, message, StringComparison.Ordinal);
        Assert.EndsWith("Declare the type the value has, or JsonElement for JSON of any shape.", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        "ctx.RunStepAsync(\"plan\", step => jobs.EnqueueAsync(new Order(1)))",
        "This step's result is declared as Acta.JobHandle, as a body that is a lone enqueue makes it. A handle is stored and cannot be "
            + "read back, so the job fails at its next entry. Await the call in a body that returns nothing, or return the handle's JobRef."
            + " To commit the job with the step, use the step's transaction. Enqueue with step.EnqueueAsync."
    )]
    [InlineData(
        "ctx.GetOrSetVariableAsync(\"plan\", () => EnqueueTypedAsync(jobs))",
        "This variable is declared as Acta.JobHandle<int>. A handle is stored and cannot be read back, so this call throws on every "
            + "execution. Store the handle's JobRef."
    )]
    public async Task The_error_on_a_handle_says_what_to_store_instead(string call, string message) =>
        Assert.Equal(message, Assert.Single(await AnalyzeAsync(call)).GetMessage());

    [Fact]
    public async Task The_error_on_a_tuple_says_what_comes_back_and_what_to_declare() =>
        Assert.Equal(
            "This step's result is declared as (long, string). A tuple's items are fields, which by default are not stored: the "
                + "attempt that runs the body gets what the body made, and after a retry or a wait the same call returns default "
                + "values in the items' place. Declare a record, whose properties are stored.",
            Assert.Single(await AnalyzeAsync("ctx.RunStepAsync(\"number\", () => Task.FromResult((1L, \"INV-7\")))")).GetMessage()
        );

    /// <summary>The text the one report on <paramref name="call"/> stands on, or null when there is none.</summary>
    private static async Task<string?> ReportedAsync(string call) =>
        (await AnalyzeAsync(call)).SingleOrDefault() is { Location: var at }
            ? at.SourceTree!.ToString().Substring(at.SourceSpan.Start, at.SourceSpan.Length)
            : null;

    private static async Task<Diagnostic[]> AnalyzeAsync(string call)
    {
        var source = $$"""
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Text.Json;
            using System.Threading.Tasks;
            using Acta;

            namespace AnalyzerTests;

            public sealed record Order(int Id);

            public sealed record Envelope(object Content);

            public static class Handler
            {
                public static async Task Run(JobContext ctx, IJobs jobs)
                {
                    await {{call}};
                }

                private static Task<JobHandle<int>> EnqueueTypedAsync(IJobs jobs) => throw new NotSupportedException();

                private static Task<T> KeepAsync<T>(JobContext ctx, Func<Task<T>> body) => ctx.RunStepAsync("keep", body);

                private static Task<object> LoadAsync() => Task.FromResult<object>(new Order(1));

                private static Task<object?> LoadOrNothingAsync() => Task.FromResult<object?>(null);

                private static Task<dynamic> LoadDynamicAsync() => Task.FromResult<dynamic>(new Order(1));

                private static Task<Order> LoadOrderAsync() => Task.FromResult(new Order(1));
            }

            public sealed class Other
            {
                public Task<T> RunStepAsync<T>(string name, Func<Task<T>> body) => body();

                public Task<T> GetOrSetVariableAsync<T>(string name, Func<Task<T>> valueFactory) => valueFactory();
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

        var diagnostics = await compilation.WithAnalyzers([new StoredObjectAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        // An analyzer that threw is reported as AD0001, and a quiet case must not pass on it.
        Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Id == "AD0001");
        return [.. diagnostics.Where(diagnostic => diagnostic.Id == "ACTA0163")];
    }
}
