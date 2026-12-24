using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// Drives <see cref="ActaManifestGenerator"/> through Roslyn over small in-memory compilations
/// and asserts the diagnostics it reports. The project references the generator as a plain project
/// (not an analyzer asset) exactly for this.
/// </summary>
public class ManifestGeneratorDiagnosticTests
{
    /// <summary>The namespace a test's project declares unless the test names another; its manifest is <c>GenTestsJobs</c>.</summary>
    internal const string GenTestsNamespace = "gen-tests";

    /// <summary>The name of the assembly a test compiles unless it compiles the framework's, which is named <c>Acta</c>.</summary>
    internal const string GenTestsAssembly = "GeneratorDiagnosticTests";

    internal static GeneratorDriverRunResult RunGenerator(
        string source,
        string? rootNamespace = null,
        string? jobNamespace = GenTestsNamespace,
        string assemblyName = GenTestsAssembly
    ) => RunGenerator(source, rootNamespace, out _, jobNamespace: jobNamespace, assemblyName: assemblyName);

    /// <summary>
    /// Runs the generator over <see cref="Compile"/>'s project and hands back the compilation with the generated source
    /// added. <paramref name="enableAotAnalyzer"/> is the <c>EnableAotAnalyzer</c> build property as the SDK hands it to
    /// analyzers, absent when null.
    /// </summary>
    internal static GeneratorDriverRunResult RunGenerator(
        string source,
        string? rootNamespace,
        out Compilation output,
        string? enableAotAnalyzer = null,
        string? jobNamespace = GenTestsNamespace,
        string assemblyName = GenTestsAssembly
    )
    {
        var options = new TestConfigOptionsProvider(rootNamespace, enableAotAnalyzer);
        var result = CSharpGeneratorDriver
            .Create(generators: [new ActaManifestGenerator().AsSourceGenerator()], optionsProvider: options)
            .RunGeneratorsAndUpdateCompilation(Compile(source, jobNamespace, assemblyName), out output, out _)
            .GetRunResult();

        // The manifest names the constants DurableNameGenerator emits, which a build runs beside it.
        CSharpGeneratorDriver
            .Create(generators: [new DurableNameGenerator().AsSourceGenerator()], optionsProvider: options)
            .RunGeneratorsAndUpdateCompilation(output, out output, out _);
        return result;
    }

    /// <summary>
    /// A project of <paramref name="source"/> that declares <paramref name="jobNamespace"/> in a file of its own, or no
    /// namespace when it is null, as a test of ACTA0154 or of the framework assembly needs.
    /// </summary>
    internal static CSharpCompilation Compile(
        string source,
        string? jobNamespace = GenTestsNamespace,
        string assemblyName = GenTestsAssembly
    )
    {
        var referencePaths = new HashSet<string>(
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator),
            StringComparer.OrdinalIgnoreCase
        )
        {
            typeof(JobAttribute).Assembly.Location,
        };

        var declaration = jobNamespace is null ? "" : $"[assembly: global::Acta.JobNamespace(\"{jobNamespace}\")]";
        return CSharpCompilation.Create(
            assemblyName,
            // A path, so a location the generator stores as a LocationInfo reports as a location in the source.
            [CSharpSyntaxTree.ParseText(source, path: "Source.cs"), CSharpSyntaxTree.ParseText(declaration)],
            referencePaths.Select(p => TestReferences.FromFile(p)),
            // The two warnings every SDK build turns off: a reference built against an older framework assembly
            // unifies with the newer one in hand, as Acta's does when these tests run on a later runtime.
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithSpecificDiagnosticOptions(
                new Dictionary<string, ReportDiagnostic> { ["CS1701"] = ReportDiagnostic.Suppress, ["CS1702"] = ReportDiagnostic.Suppress }
            )
        );
    }

    private static Diagnostic[] Of(GeneratorDriverRunResult result, string id) => [.. result.Diagnostics.Where(d => d.Id == id)];

    // ACTA0101: duplicate job name

    [Fact]
    public void Duplicate_job_name_errors_ACTA0101()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record InputOne(int Value);
            public sealed record InputTwo(int Value);

            public static class FirstHandler
            {
                [Job("dup")]
                public static void Run(InputOne input) { }
            }

            public static class SecondHandler
            {
                [Job("dup")]
                public static void Run(InputTwo input) { }
            }
            """
        );

        var errors = Of(result, "ACTA0101");
        Assert.Equal(2, errors.Length);
        Assert.All(errors, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    // ACTA0102: invalid job name

    [Theory]
    [InlineData("Send_Email")]
    [InlineData("SendEmail")]
    [InlineData("send email")]
    [InlineData("-leading-dash")]
    [InlineData("trailing-dash-")]
    [InlineData("1-starts-with-digit")]
    [InlineData("billing..send")]
    [InlineData("billing.")]
    [InlineData(".billing")]
    [InlineData("billing.-send")]
    [InlineData("sys")]
    public void Non_kebab_job_name_errors_ACTA0102(string jobName)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("{{jobName}}")]
                public static void Run() { }
            }
            """
        );

        var error = Assert.Single(Of(result, "ACTA0102"));
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
    }

    // A job name follows the runtime's name rule: dotted kebab segments, a doubled dash allowed.
    [Theory]
    [InlineData("billing.send-invoice")]
    [InlineData("a.b.c")]
    [InlineData("double--dash")]
    public void Dotted_kebab_job_name_is_valid(string jobName)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("{{jobName}}")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0102"));
    }

    [Fact]
    public void Job_name_over_128_chars_errors_ACTA0102()
    {
        var longName = string.Join("-", Enumerable.Repeat("abcde", 26));
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("{{longName}}")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0102"));
    }

    [Fact]
    public void System_prefix_outside_framework_assembly_errors_ACTA0102()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("sys.custom-sweep")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0102"));
    }

    [Fact]
    public void System_prefix_inside_framework_assembly_is_valid()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace Acta.FrameworkJobs;

            public static class Handler
            {
                [Job("sys.custom-sweep")]
                public static void Run() { }
            }
            """,
            rootNamespace: "Acta",
            jobNamespace: null,
            assemblyName: "Acta"
        );

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Kebab_job_name_is_valid()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("send-welcome-email-2")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
    }

    // ACTA0103: invalid handler signature (all variants share the ID)

    [Fact]
    public void Async_void_handler_errors_ACTA0103()
    {
        var result = RunGenerator(
            """
            using Acta;
            using System.Threading.Tasks;

            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("async-void")]
                public static async void Run(Input input) => await Task.Yield();
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    [Fact]
    public void A_parameter_after_the_framework_parameters_errors_ACTA0103()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("extra-param")]
                public static void Run(Input input, System.Threading.CancellationToken ct, string other) { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    [Fact]
    public void Invalid_parameter_order_errors_ACTA0103()
    {
        var result = RunGenerator(
            """
            using Acta;
            using System.Threading;
            using System.Threading.Tasks;

            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("bad-order")]
                public static Task Run(Input input, CancellationToken ct, JobContext ctx) => Task.CompletedTask;
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    [Theory]
    [InlineData("Input input, JobContext ctx, CancellationToken ct")]
    [InlineData("Input input, JobContext ctx")]
    public void Sync_handler_with_JobContext_errors_ACTA0103(string parameters)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            using System.Threading;

            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("sync-with-context")]
                public static void Run({{parameters}}) { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    // A handler that takes the context and no token, after its input or with none, is invoked with the context alone.
    [Theory]
    [InlineData(
        "public static Task Run(Input input, JobContext ctx) => Task.CompletedTask;",
        "global::GenTests.Handler.Run(typedRequest, ctx)"
    )]
    [InlineData("public static Task Run(JobContext ctx) => Task.CompletedTask;", "global::GenTests.Handler.Run(ctx)")]
    public void JobContext_without_CancellationToken_is_accepted_and_invoked_with_the_context(string handler, string call)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            using System.Threading.Tasks;

            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("context-no-ct")]
                {{handler}}
            }
            """,
            "GenTests",
            out var output
        );

        Assert.Empty(Of(result, "ACTA0103"));
        Assert.Equal("", CompileErrors(output));
        Assert.Contains(call, Assert.Single(result.GeneratedTrees).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Private_handler_errors_ACTA0103()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("private-handler")]
                private static void Run(Input input) { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    [Fact]
    public void Open_generic_handler_errors_ACTA0103()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("open-generic")]
                public static void Run<T>(T input) { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    // The manifest names the handler's type and calls its method from a file-local class, so a declaration it cannot
    // name, build, or reach is refused where it is written rather than by a compile error inside the generated file.
    [Theory]
    [InlineData("public sealed class Handler<T> { [Job(\"in-generic-class\")] public void Run(Input input) { } }")]
    [InlineData("public struct Handler { [Job(\"on-a-struct\")] public void Run(Input input) { } }")]
    [InlineData("public class Handler { [Job(\"protected-handler\")] protected void Run(Input input) { } }")]
    [InlineData("public class Handler { [Job(\"private-protected-handler\")] private protected void Run(Input input) { } }")]
    [InlineData("public class Outer { protected class Handler { [Job(\"in-protected-type\")] public void Run(Input input) { } } }")]
    public void A_handler_the_manifest_cannot_name_build_or_reach_errors_ACTA0103(string handler)
    {
        var result = RunGenerator(HandlerShapeSource(handler), "GenTests", out var output);

        Assert.True(Of(result, "ACTA0103").Length == 1, "no ACTA0103; the compilation says: " + CompileErrors(output));
        Assert.Equal("", CompileErrors(output));
    }

    [Theory]
    [InlineData("public struct Handler { [Job(\"static-on-a-struct\")] public static void Run(Input input) { } }")]
    [InlineData("public class Handler { [Job(\"protected-internal-handler\")] protected internal void Run(Input input) { } }")]
    public void A_handler_the_manifest_can_reach_compiles(string handler)
    {
        var result = RunGenerator(HandlerShapeSource(handler), "GenTests", out var output);

        Assert.Empty(Of(result, "ACTA0103"));
        Assert.Equal("", CompileErrors(output));
    }

    private static string HandlerShapeSource(string handler) =>
        $$"""
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);

            {{handler}}
            """;

    private static string CompileErrors(Compilation output) =>
        string.Join(
            "; ",
            output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id + " " + d.GetMessage())
        );

    [Fact]
    public void Nested_awaitable_return_errors_ACTA0103()
    {
        var result = RunGenerator(
            """
            using Acta;
            using System.Threading.Tasks;

            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("nested-awaitable")]
                public static Task<Task<int>> Run(Input input) => Task.FromResult(Task.FromResult(1));
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    [Fact]
    public void Forbidden_input_type_errors_ACTA0103()
    {
        var result = RunGenerator(
            """
            using Acta;
            using System;

            namespace GenTests;

            public static class Handler
            {
                [Job("forbidden-input")]
                public static void Run(IServiceProvider input) { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0103"));
    }

    // ACTA0103: the manifest calls the handler by name with by-value arguments, so a by-reference parameter would bind
    // an unannotated by-value overload instead.
    [Theory]
    [InlineData("public static int Run(ref Input input) => 1;", "`ref GenTests.Input input`")]
    [InlineData("public static int Run(out Input input) { input = null!; return 1; }", "`out GenTests.Input input`")]
    [InlineData("public static int Run(in Input input) => 1;", "`in GenTests.Input input`")]
    [InlineData("public static int Run(ref readonly Input input) => 1;", "`ref readonly GenTests.Input input`")]
    [InlineData(
        "public static Task Run(Input input, JobContext ctx, ref CancellationToken ct) => Task.CompletedTask;",
        "`ref System.Threading.CancellationToken ct`"
    )]
    [InlineData(
        "public static Task Run(Input input, JobContext ctx, in CancellationToken ct) => Task.CompletedTask;",
        "`in System.Threading.CancellationToken ct`"
    )]
    [InlineData(
        "public static Task Run(Input input, ref JobContext ctx, CancellationToken ct) => Task.CompletedTask;",
        "`ref Acta.JobContext ctx`"
    )]
    [InlineData(
        "public static Task Run(Input input, in JobContext ctx, CancellationToken ct) => Task.CompletedTask;",
        "`in Acta.JobContext ctx`"
    )]
    public void By_reference_parameter_errors_ACTA0103(string handler, string parameter)
    {
        var result = RunGenerator(SignatureSource(handler));

        var diagnostic = Assert.Single(Of(result, "ACTA0103"));
        Assert.Contains($"declares parameter {parameter} by reference", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData(
        "public static Task Run(Input input, CancellationToken first, CancellationToken second) => Task.CompletedTask;",
        "a second `CancellationToken` parameter, `second`"
    )]
    [InlineData(
        "public static Task Run(Input input, JobContext first, JobContext second, CancellationToken ct) => Task.CompletedTask;",
        "a second `JobContext` parameter, `second`"
    )]
    public void Duplicate_framework_parameter_errors_ACTA0103(string handler, string violation)
    {
        var result = RunGenerator(SignatureSource(handler));

        var diagnostic = Assert.Single(Of(result, "ACTA0103"));
        Assert.Contains(violation, diagnostic.GetMessage());
    }

    private static string SignatureSource(string handler) =>
        $$"""
            using Acta;
            using System.Threading;
            using System.Threading.Tasks;

            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("review-signature")]
                {{handler}}
                public static int Run(Input input) => 2;
            }
            """;

    // A contract type is named as its code spells it: a letter outside ASCII in the type, its namespace, its containing
    // type or a type argument is no error.
    [Theory]
    [InlineData("public static void Run(Größe input) { }")]
    [InlineData("public static void Run(Straße.Line input) { }")]
    [InlineData("public static void Run(Äußere.Line input) { }")]
    [InlineData("public static void Run(System.Collections.Generic.List<Größe> input) { }")]
    [InlineData("public static Größe[] Run() => null!;")]
    [InlineData("public static void Run(System.Collections.Generic.List<int> input) { }")]
    [InlineData("public static Geschäft Run() => new();")]
    public void A_contract_type_named_in_any_script_passes(string handler) =>
        Assert.Empty(RunGenerator(ContractTypeSource(handler)).Diagnostics);

    private static string ContractTypeSource(string handler) =>
        $$"""
            using Acta;

            namespace Straße
            {
                public sealed record Line(int Qty);
            }

            namespace GenTests
            {
                public sealed record Größe(int Value);
                public sealed record Geschäft;
                public static class Äußere
                {
                    public sealed record Line(int Qty);
                }

                public static class Handler
                {
                    [Job("contract-type")]
                    {{handler}}
                }
            }
            """;

    // ACTA0104: duplicate input type (warning)

    [Fact]
    public void Duplicate_input_type_warns_ACTA0104_and_keeps_both_jobs_in_the_manifest()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record SharedInput(int Value);

            public static class FirstHandler
            {
                [Job("first-job")]
                public static void Run(SharedInput input) { }
            }

            public static class SecondHandler
            {
                [Job("second-job")]
                public static void Run(SharedInput input) { }
            }
            """
        );

        var warnings = Of(result, "ACTA0104");
        Assert.Equal(2, warnings.Length);
        Assert.All(warnings, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));

        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("first-job", manifest);
        Assert.Contains("second-job", manifest);
    }

    [Fact]
    public void Multiple_no_input_handlers_do_not_warn_ACTA0104()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class SweepHandler
            {
                [Job("sweep")]
                public static void Run() { }
            }

            public static class ReapHandler
            {
                [Job("reap")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0104"));
    }

    // Multi-parameter handlers emit AOT-safe JSON converters and InputParameterTypes, so Native AOT needs no ACTA0107 error.

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    [InlineData(null)]
    public void Several_input_parameters_emit_aot_safe_json_codec_without_errors(string? enableAotAnalyzer)
    {
        var result = RunGenerator(AotSource(TwoParameters), null, out var output, enableAotAnalyzer);

        Assert.Empty(result.Diagnostics);
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("JobName: \"add-two\"", manifest);
        Assert.Contains("AddTwo(int left, int right)", manifest);
        Assert.Contains("GeneratedArgsJsonRegistration", manifest);
        Assert.Contains("ArgsJsonConverter_", manifest);
        Assert.Contains("InputParameterTypes", manifest);
    }

    [Fact]
    public void Several_input_parameters_with_nested_nullable_reference_types_compile_without_warnings_under_nullable_enable()
    {
        var source = """
            #nullable enable
            using System.Collections.Generic;
            using Acta;

            namespace GenTests;

            public static class NestedNullableHandler
            {
                [Job("nested-nullable")]
                public static void Run(
                    List<string?> items,
                    Dictionary<string, string?>? map,
                    string?[] tags,
                    KeyValuePair<string, string?> pair,
                    KeyValuePair<string, string?>? optionalPair,
                    int? count
                ) { }
            }
            """;

        var result = RunGenerator(source, null, out var output, enableAotAnalyzer: "true");

        Assert.Empty(result.Diagnostics);
        var diagnostics = output
            .GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToArray();
        Assert.Empty(diagnostics);
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("ArgsJsonConverter_", manifest);
        Assert.Contains("typeof(global::System.Collections.Generic.List<string>)", manifest);
    }

    [Theory]
    [InlineData("[Job(\"one-input\")] public static void Run(Input input) { }")]
    [InlineData("[Job(\"no-input\")] public static void Run() { }")]
    [InlineData("[Job(\"packed-two\", InputFormat = \"packed\")] public static void Run(int left, int right) { }")]
    public void A_declared_input_no_input_or_custom_format_under_the_aot_analyzer_emits_no_args_json_codec(string handler)
    {
        var result = RunGenerator(AotSource(handler), null, out var output, "true");

        Assert.Empty(result.Diagnostics);
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("GeneratedArgsJsonRegistration", manifest);
    }

    private const string TwoParameters = "[Job(\"add-two\")] public static void Run(int left, int right) { }";

    private static string AotSource(string handler) =>
        $$"""
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);

            [JobPayloadFormatDeclaration(130, "packed")]
            public sealed class Packed : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }

            public static class Handler
            {
                {{handler}}
            }
            """;

    // ACTA0108: a schedule faster than once a minute on a job that does not state what Acta keeps of it

    [Theory]
    [InlineData("5s", "6,307,200")]
    [InlineData("PT5S", "6,307,200")]
    [InlineData("1500ms", "21,024,000")]
    [InlineData("0.5m", "1,051,200")]
    [InlineData("PT59.999S", "525,608")]
    public void An_interval_under_a_minute_warns_ACTA0108_with_its_yearly_count_and_keeps_the_job(string interval, string count)
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", $"[Schedule(\"tick\", \"{interval}\")]"));

        var warning = Assert.Single(Of(result, "ACTA0108"));
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal(
            $"`[Schedule(\"tick\")]` on `[Job(\"sync\")]` fires every `{interval}`, {count} times a year, and every firing makes a new "
                + "job, kept for its `Retention`, and writes events, kept for `JobsOptions.Retention`. State both on the job, "
                + "for example `EventRecording = EventRecording.Failures, Retention = \"1d\"`: `Failures` keeps failed attempts "
                + "and control actions, `EventRecording.Audit` keeps every event.",
            warning.GetMessage()
        );
        AssertEmitted(result, "sync");
    }

    [Theory]
    [InlineData("1m")]
    [InlineData("PT1M")]
    [InlineData("60s")]
    [InlineData("60000ms")]
    [InlineData("1h")]
    public void An_interval_of_a_minute_or_more_is_silent(string interval)
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", $"[Schedule(\"tick\", \"{interval}\")]"));

        Assert.Empty(result.Diagnostics);
        AssertEmitted(result, "sync");
    }

    [Theory]
    [InlineData("\"* * * * * *\"")]
    [InlineData("\"*/5 * * * * *\"")]
    [InlineData("\"0,30 * * * * *\"")]
    [InlineData("\"0-5 0 * * * *\"")]
    [InlineData("\"@every_second\"")]
    [InlineData("\"@EVERY_SECOND\"")]
    [InlineData("\"*/30 * * * * *\"")]
    public void A_cron_that_can_fire_more_than_once_a_minute_warns_ACTA0108_and_keeps_the_job(string cron)
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", $"[Schedule(\"tick\", {cron})]"));

        var warning = Assert.Single(Of(result, "ACTA0108"));
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.StartsWith("`[Schedule(\"tick\")]` on `[Job(\"sync\")]` has the cron `", warning.GetMessage());
        AssertEmitted(result, "sync");
    }

    [Fact]
    public void The_cron_warning_names_the_expression_and_says_it_has_no_count()
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", "[Schedule(\"tick\", \"*/5 * * * * *\")]"));

        Assert.Equal(
            "`[Schedule(\"tick\")]` on `[Job(\"sync\")]` has the cron `*/5 * * * * *`, which can fire more than once a minute, and "
                + "every firing makes a new job, kept for its `Retention`, and writes events, kept for `JobsOptions.Retention`. "
                + "State both on the job, for example `EventRecording = EventRecording.Failures, Retention = \"1d\"`: "
                + "`Failures` keeps failed attempts and control actions, `EventRecording.Audit` keeps every event.",
            Assert.Single(Of(result, "ACTA0108")).GetMessage()
        );
        AssertEmitted(result, "sync");
    }

    [Fact]
    public void A_permanent_job_under_a_minute_warns_to_state_event_recording()
    {
        var result = RunGenerator(
            FrequentSource("[Job(\"sync\", ScheduledDelivery = ScheduledDelivery.Permanent)]", "[Schedule(\"tick\", \"PT5S\")]")
        );

        Assert.Equal(
            "`[Schedule(\"tick\")]` on `[Job(\"sync\")]` fires every `PT5S`, 6,307,200 times a year, and every firing writes "
                + "events, kept for `JobsOptions.Retention`. State `EventRecording` on the job to say which events to keep: "
                + "`EventRecording.Failures` keeps failed attempts and control actions, `EventRecording.Audit` keeps every event.",
            Assert.Single(Of(result, "ACTA0108")).GetMessage()
        );
        AssertEmitted(result, "sync");
    }

    // A five-field cron fires at most once a minute, and so does a seconds field that is one plain number.
    [Theory]
    [InlineData("\"* * * * *\"")]
    [InlineData("\"*/5 * * * *\"")]
    [InlineData("\"0 * * * * *\"")]
    [InlineData("\"0 */5 * * * *\"")]
    [InlineData("\"30 0 * * * *\"")]
    [InlineData("\"@every_minute\"")]
    [InlineData("\"@hourly\"")]
    public void A_cron_that_fires_at_most_once_a_minute_is_silent(string cron)
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", $"[Schedule(\"tick\", {cron})]"));

        Assert.Empty(result.Diagnostics);
        AssertEmitted(result, "sync");
    }

    // A permanent job reuses one job row, so its events are what a firing adds: stating EventRecording, whatever its value,
    // silences the warning.
    [Theory]
    [InlineData("[Job(\"sync\", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Failures)]")]
    [InlineData("[Job(\"sync\", ScheduledDelivery = ScheduledDelivery.Permanent, EventRecording = EventRecording.Audit)]")]
    public void A_permanent_job_that_states_its_event_recording_is_silent(string job)
    {
        var result = RunGenerator(FrequentSource(job, "[Schedule(\"tick\", \"PT5S\")]", "[Schedule(\"tock\", \"*/5 * * * * *\")]"));

        Assert.Empty(result.Diagnostics);
        AssertEmitted(result, "sync");
    }

    [Fact]
    public void A_per_occurrence_job_that_states_only_its_event_recording_warns_ACTA0108_for_its_job_rows_too()
    {
        var result = RunGenerator(
            FrequentSource(
                "[Job(\"sync\", ScheduledDelivery = ScheduledDelivery.PerOccurrence, EventRecording = EventRecording.Failures)]",
                "[Schedule(\"tick\", \"PT5S\")]"
            )
        );

        Assert.Equal(
            "`[Schedule(\"tick\")]` on `[Job(\"sync\")]` fires every `PT5S`, 6,307,200 times a year, and every firing makes a new "
                + "job, kept for its `Retention`, and writes events, kept for `JobsOptions.Retention`. State both on the job, "
                + "for example `EventRecording = EventRecording.Failures, Retention = \"1d\"`: `Failures` keeps failed attempts "
                + "and control actions, `EventRecording.Audit` keeps every event.",
            Assert.Single(Of(result, "ACTA0108")).GetMessage()
        );
        AssertEmitted(result, "sync");
    }

    [Theory]
    [InlineData("Retention = \"1d\"", 1)]
    [InlineData("EventRecording = EventRecording.Audit, Retention = \"90d\"", 0)]
    [InlineData("EventRecording = EventRecording.Failures, Retention = null", 0)]
    public void A_per_occurrence_job_is_silent_only_when_it_states_both(string arguments, int warnings)
    {
        var result = RunGenerator(
            FrequentSource(
                $"[Job(\"sync\", ScheduledDelivery = ScheduledDelivery.PerOccurrence, {arguments})]",
                "[Schedule(\"tick\", \"PT5S\", MaxOutstanding = 2)]"
            )
        );

        Assert.Equal(warnings, Of(result, "ACTA0108").Length);
        Assert.Equal(warnings, result.Diagnostics.Length);
        AssertEmitted(result, "sync");
    }

    // An interval states its rate and a cron's is not computed, so the shortest interval is named ahead of any cron.
    [Theory]
    [InlineData(
        "[Schedule(\"fast\", \"PT10S\")]",
        "[Schedule(\"faster\", \"PT5S\")]",
        "`[Schedule(\"faster\")]` on `[Job(\"sync\")]` fires every `PT5S`"
    )]
    [InlineData(
        "[Schedule(\"faster\", \"5s\")]",
        "[Schedule(\"fast\", \"10s\")]",
        "`[Schedule(\"faster\")]` on `[Job(\"sync\")]` fires every `5s`"
    )]
    [InlineData(
        "[Schedule(\"cron\", \"*/5 * * * * *\")]",
        "[Schedule(\"fast\", \"PT30S\")]",
        "`[Schedule(\"fast\")]` on `[Job(\"sync\")]` fires every `PT30S`"
    )]
    [InlineData(
        "[Schedule(\"first\", \"*/5 * * * * *\")]",
        "[Schedule(\"second\", \"* * * * * *\")]",
        "`[Schedule(\"first\")]` on `[Job(\"sync\")]` has the cron `*/5 * * * * *`"
    )]
    public void A_job_with_several_fast_schedules_warns_once_naming_the_fastest(string first, string second, string named)
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", first, second, "[Schedule(\"slow\", \"1h\")]"));

        Assert.StartsWith(named, Assert.Single(Of(result, "ACTA0108")).GetMessage());
        AssertEmitted(result, "sync");
    }

    // The warning speaks to the declared rate: windows, bounds and environments do not lower it.
    [Theory]
    [InlineData("Availability = \"office-hours\"")]
    [InlineData("StartAtUtc = \"2027-01-01T00:00:00Z\", EndBeforeUtc = \"2027-01-02T00:00:00Z\"")]
    [InlineData("Environments = new[] { \"staging\" }")]
    public void Windows_bounds_and_environments_do_not_silence_ACTA0108(string arguments)
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", $"[Schedule(\"tick\", \"PT5S\", {arguments})]"));

        Assert.Single(Of(result, "ACTA0108"));
        AssertEmitted(result, "sync");
    }

    [Fact]
    public void A_calendar_schedule_is_silent()
    {
        var result = RunGenerator(FrequentSource("[Job(\"sync\")]", "[Schedule(\"pay-day\", Calendar = \"pay-days\")]"));

        Assert.Empty(result.Diagnostics);
        AssertEmitted(result, "sync");
    }

    private static string FrequentSource(string job, params string[] schedules) =>
        $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                {{job}}
                {{string.Join(" ", schedules)}}
                public static void Run() { }
            }
            """;

    private static void AssertEmitted(GeneratorDriverRunResult result, string jobName) =>
        Assert.Contains($"JobName: \"{jobName}\"", Assert.Single(result.GeneratedTrees).ToString());

    // ACTA0105: invalid policy value

    [Fact]
    public void Malformed_duration_errors_ACTA0105()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-duration", ExecutionTimeout = "10 minutes")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Fact]
    public void Malformed_Retention_errors_ACTA0105()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-retention", Retention = "junk")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Fact]
    public void Rate_written_as_an_interval_errors_ACTA0105_and_shows_the_rate_form()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-rate", RateLimit = "1/4s")]
                public static void Run() { }
            }
            """
        );

        var diagnostic = Assert.Single(Of(result, "ACTA0105"));
        Assert.Contains("one every four seconds is \"15/m\"", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("32768", "32768")]
    [InlineData("int.MaxValue", "2147483647")]
    public void MaxAttempts_outside_one_to_32767_errors_ACTA0105(string attempts, string value)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-attempts", MaxAttempts = {{attempts}})]
                public static void Run() { }
            }
            """
        );

        var message = Assert.Single(Of(result, "ACTA0105")).GetMessage();
        Assert.Contains($"`MaxAttempts` value `{value}`", message, StringComparison.Ordinal);
        Assert.Contains("from 1 to 32767", message, StringComparison.Ordinal);
        Assert.Contains("ctx.RescheduleAsync", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32767)]
    public void The_ends_of_the_MaxAttempts_range_build(int attempts)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bounded-attempts", MaxAttempts = {{attempts}})]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0105"));
        Assert.Contains($"MaxAttempts: {attempts},", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Fact]
    public void The_build_and_the_runtime_allow_the_same_largest_MaxAttempts() =>
        Assert.Equal(JobDefinitionRegistration.MaxMaxAttempts, JobPolicyReader.MaxMaxAttempts);

    [Theory]
    [InlineData("0s")]
    [InlineData("2147484s")]
    [InlineData("25d")]
    public void An_ExecutionTimeout_outside_one_second_to_24_days_errors_ACTA0105(string timeout)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-timeout", ExecutionTimeout = "{{timeout}}")]
                public static void Run() { }
            }
            """
        );

        var message = Assert.Single(Of(result, "ACTA0105")).GetMessage();
        Assert.Contains($"`ExecutionTimeout` value `{timeout}`", message, StringComparison.Ordinal);
        Assert.Contains("from 1 second to 2147483 seconds", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("1s", 1)]
    [InlineData("2147483s", 2147483)]
    public void The_ends_of_the_ExecutionTimeout_range_build(string timeout, int seconds)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bounded-timeout", ExecutionTimeout = "{{timeout}}")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0105"));
        Assert.Contains($"ExecutionTimeoutSeconds = {seconds},", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Fact]
    public void The_build_and_the_runtime_allow_the_same_longest_ExecutionTimeout() =>
        Assert.Equal(JobDefinitionRegistration.MaxExecutionTimeoutSeconds, JobPolicyReader.MaxExecutionTimeoutSeconds);

    [Fact]
    public void Concurrency_limit_is_emitted_into_the_descriptor()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("limited", ConcurrencyLimit = 7)]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0105"));
        Assert.Contains("ConcurrencyLimit = 7,", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1025)]
    public void Concurrency_limit_outside_one_to_1024_errors_ACTA0105(int limit)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("limited", ConcurrencyLimit = {{limit}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Theory]
    [InlineData("10 seconds")]
    [InlineData("8h..1m")]
    public void A_backoff_that_does_not_parse_errors_ACTA0105_and_shows_both_forms(string expression)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-backoff", Backoff = "{{expression}}")]
                public static void Run() { }
            }
            """
        );

        Assert.Equal(
            $"`[Job]` argument `Backoff` value `\"{expression}\"` is not a backoff. Write one delay (`\"30s\"`) or a curve of first delay, "
                + "longest delay, factor and jitter (`\"1m..8h x2 ~10%\"`). The framework default is used until corrected.",
            Assert.Single(Of(result, "ACTA0105")).GetMessage()
        );
    }

    [Fact]
    public void Backoff_multiplier_below_one_errors_ACTA0105()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-multiplier", Backoff = "1s..2s x0.5")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Fact]
    public void Backoff_jitter_outside_unit_interval_errors_ACTA0105()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-jitter", Backoff = "1s..2s ~101%")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Fact]
    public void Backoff_over_64_chars_errors_ACTA0105()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-backoff-length", Backoff = "1s..2s                                                     x2 ~10%")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Theory]
    [InlineData("1s..2s exact")]
    [InlineData("1s..2s x2 x3")]
    [InlineData("1s..2s ~10% ~20%")]
    public void Backoff_removed_exact_or_duplicate_clauses_error_ACTA0105(string expression)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-backoff-clause", Backoff = "{{expression}}")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Fact]
    public void Backoff_huge_numeral_errors_ACTA0105_instead_of_crashing()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("huge-numeral", Backoff = "99999999999999999999d")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    // An ISO duration longer than a TimeSpan holds is reported as any other bad duration, on [Job] and on [Schedule].
    [Theory]
    [InlineData("[Job(\"huge-iso\", Backoff = \"PT300000000H\")]")]
    [InlineData("[Job(\"huge-iso\", ExecutionTimeout = \"PT300000000H\")]")]
    [InlineData("[Job(\"huge-iso\", Deadline = \"PT300000000H\")]")]
    [InlineData("[Job(\"huge-iso\", Retention = \"PT300000000H\")]")]
    [InlineData(
        "[Job(\"huge-iso\")] [Schedule(\"tick\", \"0 * * * *\", ExpireAfter = \"PT300000000H\", ExpireAction = ScheduleExpireAction.Continue)]"
    )]
    public void An_iso_duration_too_long_for_a_timespan_errors_ACTA0105_instead_of_crashing(string attributes)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                {{attributes}}
                public static void Run() { }
            }
            """
        );

        Assert.Null(Assert.Single(result.Results).Exception);
        Assert.Single(Of(result, "ACTA0105"));
    }

    [Theory]
    [InlineData("Priority = (JobPriority)42")]
    [InlineData("Priority = JobPriority.Unspecified")]
    [InlineData("AlertProfile = (AlertProfile)42")]
    [InlineData("AlertProfile = AlertProfile.Unspecified")]
    [InlineData("TenantRequirement = (TenantRequirement)42")]
    [InlineData("TenantRequirement = TenantRequirement.Unspecified")]
    public void An_undeclarable_policy_value_errors_ACTA0105(string policy)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-policy", {{policy}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Theory]
    [InlineData("(FiringFailurePolicy)42")]
    [InlineData("FiringFailurePolicy.Unspecified")]
    public void An_undeclarable_firing_failure_policy_errors_ACTA0105(string policy)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-firing-policy", FiringFailurePolicy = {{policy}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Fact]
    public void Firing_failure_policy_is_emitted_into_the_descriptor_and_defaults_to_Continue()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("pausing", FiringFailurePolicy = FiringFailurePolicy.Pause)]
                public static void Pausing() { }

                [Job("continuing")]
                public static void Continuing() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("FiringFailurePolicy: global::Acta.FiringFailurePolicy.Pause,", source);
        Assert.Contains("FiringFailurePolicy: global::Acta.FiringFailurePolicy.Continue,", source);
    }

    [Theory]
    [InlineData("(EventRecording)42")]
    [InlineData("EventRecording.Unspecified")]
    public void An_undeclarable_event_recording_errors_ACTA0105(string level)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-recording", EventRecording = {{level}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Theory]
    [InlineData("(ScheduledDelivery)42")]
    [InlineData("ScheduledDelivery.Unspecified")]
    public void An_undeclarable_scheduled_delivery_errors_ACTA0105(string delivery)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-delivery", ScheduledDelivery = {{delivery}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    [Fact]
    public void Scheduled_delivery_is_emitted_into_the_descriptor_and_defaults_to_PerOccurrence()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("per-occurrence")]
                public static void PerOccurrence() { }

                [Job("permanent", ScheduledDelivery = ScheduledDelivery.Permanent)]
                public static void Permanent() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("ScheduledDelivery: global::Acta.ScheduledDelivery.PerOccurrence,", source);
        Assert.Contains("ScheduledDelivery: global::Acta.ScheduledDelivery.Permanent,", source);
    }

    [Fact]
    public void Valid_policy_values_produce_no_diagnostics()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("good-policy", MaxAttempts = 3, Backoff = "1s..2m x2 ~20%",
                    ExecutionTimeout = "10m", Priority = JobPriority.High)]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void Iso_durations_are_accepted_without_diagnostics()
    {
        // ISO-8601 time-only durations are a first-class alternate spelling of the human syntax,
        // not a nudge-worthy variant; they compile silently.
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("iso-durations", Backoff = "PT1M..PT8H x2 ~10%", ExecutionTimeout = "PT30S")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        Assert.Contains("iso-durations", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Fact]
    public void Uppercase_human_duration_unit_errors_ACTA0142()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-unit", Backoff = "1M")]
                public static void Run() { }
            }
            """
        );

        var error = Assert.Single(Of(result, "ACTA0142"));
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
    }

    [Fact]
    public void Unknown_week_unit_errors_ACTA0142()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-week-unit", ExecutionTimeout = "2w")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0142"));
    }

    [Fact]
    public void Day_duration_unit_is_valid()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("day-execution-timeout", ExecutionTimeout = "1d")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("ExecutionTimeoutSeconds = 86400,", manifest);
    }

    [Fact]
    public void Retention_duration_string_is_accepted()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("job-retention", Retention = "90d")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("RetentionSeconds = 7776000,", manifest);
    }

    [Fact]
    public void Retention_never_is_the_largest_retention_the_column_holds()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("kept-for-good", Retention = "never")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        Assert.Contains("RetentionSeconds = 2147483647,", Assert.Single(result.GeneratedTrees).ToString());
    }

    // The word belongs to Retention alone: a timeout, a deadline or an expiry takes a duration.
    [Theory]
    [InlineData("[Job(\"no-timeout\", ExecutionTimeout = \"never\")]")]
    [InlineData("[Job(\"no-deadline\", Deadline = \"never\")]")]
    [InlineData(
        "[Job(\"no-expiry\")] [Schedule(\"tick\", \"0 * * * *\", ExpireAfter = \"never\", ExpireAction = ScheduleExpireAction.Continue)]"
    )]
    public void Never_is_refused_for_every_duration_but_Retention_ACTA0105(string attributes)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                {{attributes}}
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0105"));
    }

    // ACTA0121: invalid schedule declaration

    [Fact]
    public void Schedule_without_Job_errors_ACTA0121()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Schedule("orphan", "0 * * * *")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0121"));
    }

    [Fact]
    public void Duplicate_schedule_name_on_one_handler_errors_ACTA0121()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("dup-schedule")]
                [Schedule("tick", "0 * * * *")]
                [Schedule("tick", "0 0 * * *")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0121"));
    }

    [Theory]
    [InlineData("Every Morning")]
    [InlineData("Sched_1042")]
    [InlineData("_sched")]
    [InlineData("sched_")]
    [InlineData("-sched")]
    [InlineData("sched-")]
    public void Non_kebab_schedule_name_errors_ACTA0121(string scheduleName)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-schedule-name")]
                [Schedule("{{scheduleName}}", "0 0 * * *")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0121"));
    }

    [Theory]
    [InlineData("1042")]
    [InlineData("charge.1042")]
    [InlineData("item.0")]
    [InlineData("audit.job_019a4f3b")]
    [InlineData("sched_1042")]
    public void Relaxed_data_name_schedule_name_is_valid(string scheduleName)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("good-schedule-name")]
                [Schedule("{{scheduleName}}", "0 0 * * *")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0121"));
    }

    [Fact]
    public void Blank_schedule_expression_errors_ACTA0121()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("blank-expression")]
                [Schedule("tick", "   ")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0121"));
    }

    [Fact]
    public void Blank_environment_entry_errors_ACTA0121()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("blank-environment")]
                [Schedule("tick", "0 * * * *", Environments = new[] { "production", " " })]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0121"));
    }

    // ACTA0124: invalid schedule capacity; ACTA0125: capacity above the one slot of a Permanent definition

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Max_outstanding_below_one_errors_ACTA0124(int maxOutstanding)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("no-capacity", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]
                [Schedule("tick", "0 * * * *", MaxOutstanding = {{maxOutstanding}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0124"));
        Assert.Empty(Of(result, "ACTA0125"));
    }

    [Theory]
    [InlineData("(ScheduleFullBehavior)42")]
    [InlineData("ScheduleFullBehavior.Unspecified")]
    public void An_undeclarable_full_behavior_errors_ACTA0124(string behavior)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-full-behavior", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]
                [Schedule("tick", "0 * * * *", FullBehavior = {{behavior}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0124"));
    }

    [Fact]
    public void Max_outstanding_above_one_on_a_permanent_definition_errors_ACTA0125()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("slot-capacity", ScheduledDelivery = ScheduledDelivery.Permanent)]
                [Schedule("tick", "0 * * * *", MaxOutstanding = 3)]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0125"));
        Assert.Empty(Of(result, "ACTA0124"));
    }

    [Fact]
    public void Schedule_capacity_is_emitted_into_the_descriptor_and_defaults_to_one_and_Wait()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("per-occurrence")]
                [Schedule("tick", "0 * * * *", MaxOutstanding = 3, FullBehavior = ScheduleFullBehavior.Skip)]
                public static void PerOccurrence() { }

                [Job("permanent", ScheduledDelivery = ScheduledDelivery.Permanent)]
                [Schedule("tock", "0 * * * *")]
                public static void Permanent() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("MaxOutstanding: 3,", source);
        Assert.Contains("FullBehavior: global::Acta.ScheduleFullBehavior.Skip,", source);
        Assert.Contains("MaxOutstanding: 1,", source);
        Assert.Contains("FullBehavior: global::Acta.ScheduleFullBehavior.Wait,", source);
    }

    // ACTA0124 for the misfire strategy; ACTA0126: an expiration is an ExpireAfter and an ExpireAction together, or neither

    [Theory]
    [InlineData("CatchUpLatest")]
    [InlineData("CatchUpAll")]
    public void A_catch_up_misfire_strategy_is_emitted_into_the_descriptor(string strategy)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("catch-up", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]
                [Schedule("tick", "0 * * * *", MisfireStrategy = MisfireStrategy.{{strategy}})]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        Assert.Contains($"MisfireStrategy: global::Acta.MisfireStrategy.{strategy},", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Theory]
    [InlineData("(MisfireStrategy)42")]
    [InlineData("MisfireStrategy.Unspecified")]
    public void An_undeclarable_misfire_strategy_errors_ACTA0124(string strategy)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-misfire")]
                [Schedule("tick", "0 * * * *", MisfireStrategy = {{strategy}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0124"));
    }

    [Theory]
    [InlineData("\"Central European Standard Time\"")]
    [InlineData("\"Eastern Standard Time\"")]
    [InlineData("\"localtime\"")]
    [InlineData("\"GMT\"")]
    [InlineData("\"../etc/passwd\"")]
    [InlineData("\" Europe/Ljubljana\"")]
    public void A_non_iana_time_zone_id_errors_ACTA0124(string timeZoneId)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-tz")]
                [Schedule("tick", "0 * * * *", TimeZoneId = {{timeZoneId}})]
                public static void Run() { }
            }
            """
        );

        var diagnostic = Assert.Single(Of(result, "ACTA0124"));
        Assert.Contains("IANA", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("null", "UTC")]
    [InlineData("\"\"", "UTC")]
    [InlineData("\"   \"", "UTC")]
    [InlineData("\"UTC\"", "UTC")]
    [InlineData("\"Europe/Ljubljana\"", "Europe/Ljubljana")]
    [InlineData("\"America/New_York\"", "America/New_York")]
    [InlineData("\"America/Argentina/Buenos_Aires\"", "America/Argentina/Buenos_Aires")]
    [InlineData("\"Etc/GMT+5\"", "Etc/GMT+5")]
    public void An_iana_utc_or_blank_time_zone_id_emits_cleanly(string literal, string expected)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("good-tz")]
                [Schedule("tick", "0 * * * *", TimeZoneId = {{literal}})]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        Assert.Contains($"TimeZoneId: \"{expected}\",", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Fact]
    public void Schedule_expiration_is_emitted_into_the_descriptor_and_defaults_to_none()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("expiring", ScheduledDelivery = ScheduledDelivery.PerOccurrence)]
                [Schedule("tick", "0 * * * *", ExpireAfter = "1h", ExpireAction = ScheduleExpireAction.Continue)]
                public static void Expiring() { }

                [Job("lasting")]
                [Schedule("tock", "0 * * * *")]
                public static void Lasting() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("ExpireAfterSeconds: 3600,", source);
        Assert.Contains("ExpireAction: global::Acta.ScheduleExpireAction.Continue,", source);
        Assert.Contains("ExpireAfterSeconds: null,", source);
        Assert.Contains("ExpireAction: global::Acta.ScheduleExpireAction.Unspecified,", source);
    }

    [Theory]
    [InlineData("ExpireAfter = \"1h\"")]
    [InlineData("ExpireAction = ScheduleExpireAction.Pause")]
    [InlineData("ExpireAfter = \"0s\", ExpireAction = ScheduleExpireAction.Continue")]
    [InlineData("ExpireAfter = \"PT1H\", ExpireAction = (ScheduleExpireAction)42")]
    public void A_partial_or_out_of_range_expiration_errors_ACTA0126(string expiration)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("half-expiring")]
                [Schedule("tick", "0 * * * *", {{expiration}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0126"));
    }

    [Fact]
    public void An_expiry_that_is_no_duration_is_reported_against_the_schedule_attribute()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("expiring")]
                [Schedule("tick", "0 * * * *", ExpireAfter = "soon", ExpireAction = ScheduleExpireAction.Continue)]
                public static void Run() { }
            }
            """
        );

        var diagnostic = Assert.Single(Of(result, "ACTA0105"));
        Assert.Contains("`[Schedule]` argument `ExpireAfter`", diagnostic.GetMessage());
    }

    // ACTA0127: a schedule's occurrences come from an expression or a named calendar

    [Fact]
    public void A_calendar_schedule_emits_the_calendar_kind_with_its_name_as_the_expression()
    {
        // The catalog that publishes `pay-days` is read at worker start, so the binding builds.
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("payroll")]
                [Schedule("pay-day", Calendar = "pay-days")]
                public static void Run() { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("Expression: \"pay-days\",", source);
        Assert.Contains("ExpressionKind: global::Acta.ScheduleExpressionKind.Calendar,", source);
        Assert.Contains("AvailabilityCalendarName: null)", source);
        Assert.DoesNotContain("Origin:", source);
        Assert.DoesNotContain("Version:", source);
    }

    [Fact]
    public void An_availability_calendar_is_emitted_beside_an_expression()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("support-sweep")]
                [Schedule("tick", "0 * * * *", Availability = "office-hours")]
                public static void Run() { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("ExpressionKind: global::Acta.ScheduleExpressionKind.Cron,", source);
        Assert.Contains("AvailabilityCalendarName: \"office-hours\")", source);
    }

    [Theory]
    [InlineData("\"tick\", \"0 * * * *\", Calendar = \"pay-days\"")]
    [InlineData("\"tick\"")]
    [InlineData("\"tick\", Calendar = \" \"")]
    [InlineData("\"tick\", Calendar = \"Pay Days\"")]
    [InlineData("\"tick\", \"0 * * * *\", Availability = \"\"")]
    [InlineData("\"tick\", \"0 * * * *\", Availability = \"Office Hours\"")]
    public void An_incomplete_schedule_source_errors_ACTA0127(string arguments)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("half-sourced")]
                [Schedule({{arguments}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0127"));
        Assert.Empty(Of(result, "ACTA0121"));
        Assert.Empty(Of(result, "ACTA0122"));
    }

    // ACTA0129: a schedule's bounds are UTC instants, the start before the end

    [Fact]
    public void Schedule_bounds_are_emitted_as_utc_instants_after_the_availability_calendar()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("year-end")]
                [Schedule("push", "0 * * * *", StartAtUtc = "2027-12-01T00:00:00Z", EndBeforeUtc = "2028-01-01T00:00:00Z")]
                public static void Run() { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        var start = new DateTime(2027, 12, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var end = new DateTime(2028, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        Assert.Contains("AvailabilityCalendarName: null,", source);
        Assert.Contains($"StartAtUtc: new global::System.DateTime({start}L, global::System.DateTimeKind.Utc),", source);
        Assert.Contains($"EndBeforeUtc: new global::System.DateTime({end}L, global::System.DateTimeKind.Utc))", source);
    }

    [Fact]
    public void A_schedule_with_only_a_start_emits_no_end()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("from-launch")]
                [Schedule("tick", "0 * * * *", StartAtUtc = "2027-12-01T00:00:00Z")]
                public static void Run() { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("StartAtUtc: new global::System.DateTime(", source);
        Assert.DoesNotContain("EndBeforeUtc:", source);
    }

    [Theory]
    [InlineData("StartAtUtc = \"2027-12-01\"")]
    [InlineData("StartAtUtc = \"2027-12-01T00:00:00\"")]
    [InlineData("EndBeforeUtc = \"2027-12-01T00:00:00+01:00\"")]
    [InlineData("StartAtUtc = \"2027-12-01T24:00:00Z\"")]
    [InlineData("StartAtUtc = \"2028-01-01T00:00:00Z\", EndBeforeUtc = \"2027-12-01T00:00:00Z\"")]
    [InlineData("StartAtUtc = \"2027-12-01T00:00:00Z\", EndBeforeUtc = \"2027-12-01T00:00:00Z\"")]
    public void An_incomplete_schedule_bound_errors_ACTA0129(string bounds)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("half-bounded")]
                [Schedule("tick", "0 * * * *", {{bounds}})]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0129"));
        Assert.Empty(Of(result, "ACTA0121"));
        Assert.Empty(Of(result, "ACTA0122"));
    }

    // ACTA0122: invalid schedule expression

    [Theory]
    [InlineData("nonsense")]
    [InlineData("* * *")]
    [InlineData("99 * * * *")]
    [InlineData("* 25 * * *")]
    [InlineData("* * 32 * *")]
    [InlineData("* * * 13 *")]
    [InlineData("* * * * 8")]
    [InlineData("*/0 * * * *")]
    [InlineData("/5 * * * *")]
    [InlineData("- * * * *")]
    [InlineData("* * L-31 * *")]
    [InlineData("* * W * *")]
    [InlineData("* * * * L")]
    [InlineData("@nonsense")]
    public void Invalid_cron_expression_errors_ACTA0122(string expression)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-cron")]
                [Schedule("tick", "{{expression}}")]
                public static void Run() { }
            }
            """
        );

        var error = Assert.Single(Of(result, "ACTA0122"));
        Assert.Equal(DiagnosticSeverity.Error, error.Severity);
    }

    [Theory]
    [InlineData("PT-5M")]
    [InlineData("PT0S")]
    [InlineData("P")]
    [InlineData("5x")]
    [InlineData("0s")]
    [InlineData("500ms")]
    [InlineData("PT0.5S")]
    [InlineData("PT1.0000001S")]
    [InlineData("P1M")]
    [InlineData("P1Y")]
    [InlineData("P1Y2M3D")]
    [InlineData("P1MT1H")]
    [InlineData("P10675200D")]
    [InlineData("5.m")]
    public void Invalid_interval_errors_ACTA0122(string expression)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("bad-interval")]
                [Schedule("tick", "{{expression}}")]
                public static void Run() { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0122"));
    }

    [Theory]
    [InlineData("0 8 * * *")]
    [InlineData("0 0 * * MON-FRI")]
    [InlineData("0 0 1 JAN *")]
    [InlineData("*/15 * * * * *")]
    [InlineData("0 9-17/2 * * 1-5")]
    [InlineData("0 0 L * *")]
    [InlineData("0 0 * * 1#2")]
    [InlineData("0 0 ? * 1")]
    [InlineData("0 ? * * *")]
    [InlineData("0 9 L-5W * *")]
    [InlineData("0 9 L-0 * *")]
    [InlineData("0 9 15w * *")]
    [InlineData("0 9 l * *")]
    [InlineData("0 9 * * 5l")]
    [InlineData("@daily")]
    [InlineData("0\\t8\\t*\\t*\\t*")]
    [InlineData("PT5M")]
    [InlineData("P1D")]
    [InlineData("P30D")]
    [InlineData("P1DT30M")]
    [InlineData("5m")]
    [InlineData("10s")]
    [InlineData("1s")]
    [InlineData("1.5h")]
    [InlineData("1.13s")]
    public void Valid_schedule_expressions_produce_no_diagnostics(string expression)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("good-cron")]
                [Schedule("tick", "{{expression}}")]
                public static void Run() { }
            }
            """
        );

        // A valid expression faster than once a minute still warns ACTA0108, which speaks to its rate.
        Assert.Empty(result.Diagnostics.Where(d => d.Id != "ACTA0108"));
    }

    [Fact]
    public void A_schedule_description_with_a_newline_and_a_quote_generates_valid_code()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("described")]
                [Schedule("tick", "0 * * * *", Description = "first line\nsecond \"line\"")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        Assert.DoesNotContain(result.GeneratedTrees.SelectMany(t => t.GetDiagnostics()), d => d.Severity == DiagnosticSeverity.Error);
    }

    // ACTA0123: scheduled input not constructible

    [Fact]
    public void Scheduled_input_without_parameterless_ctor_errors_ACTA0123()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("scheduled-bad-input")]
                [Schedule("tick", "0 * * * *")]
                public static void Run(Input input) { }
            }
            """
        );

        Assert.Single(Of(result, "ACTA0123"));
    }

    // Payload format inference: a get-only property is state the payload must carry.

    [Theory]
    [InlineData(
        """
            public sealed class Invoice
            {
                public Invoice() { }

                [System.Text.Json.Serialization.JsonConstructor]
                public Invoice(int number) => Number = number;

                public int Number { get; }
            }
            """
    )]
    [InlineData(
        """
            public readonly struct Invoice
            {
                [System.Text.Json.Serialization.JsonConstructor]
                public Invoice(int number) => Number = number;

                public int Number { get; }
            }
            """
    )]
    public void Get_only_input_state_travels_as_json(string inputDeclaration)
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            {{inputDeclaration}}

            public static class Handler
            {
                [Job("invoice")]
                public static void Run(Invoice input) { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        Assert.Contains("InputPayloadFormat: global::Acta.JobPayloadFormat.Json,", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Fact]
    public void A_result_with_get_only_state_is_kept()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed class Receipt
            {
                public Receipt() { }

                [System.Text.Json.Serialization.JsonConstructor]
                public Receipt(string code) => Code = code;

                public string Code { get; }
            }

            public static class Handler
            {
                [Job("receipt")]
                public static Receipt Run() => new("r-1");
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("ResultType: typeof(global::GenTests.Receipt),", manifest);
        Assert.Contains("ResultPayloadFormat: global::Acta.JobPayloadFormat.Json,", manifest);
    }

    // ACTA0131: invalid payload format declaration

    private const string SerializerBody = """
        public JobPayloadFormat Format => default;
        public JobPayload Serialize<T>(T value) => default!;
        public T Deserialize<T>(JobPayload payload) => default!;
        """;

    [Fact]
    public void Payload_format_id_below_128_errors_ACTA0131()
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            [JobPayloadFormatDeclaration(5, "my-format")]
            public sealed class MyFormat : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }
            """
        );

        Assert.Single(Of(result, "ACTA0131"));
    }

    [Fact]
    public void Non_kebab_payload_format_name_errors_ACTA0131()
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            [JobPayloadFormatDeclaration(130, "MyFormat")]
            public sealed class MyFormat : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }
            """
        );

        Assert.Single(Of(result, "ACTA0131"));
    }

    [Fact]
    public void Builtin_payload_format_name_errors_ACTA0131()
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            [JobPayloadFormatDeclaration(130, "json")]
            public sealed class MyFormat : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }
            """
        );

        Assert.Single(Of(result, "ACTA0131"));
    }

    [Fact]
    public void Duplicate_payload_format_id_errors_ACTA0131()
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            [JobPayloadFormatDeclaration(130, "format-one")]
            public sealed class FormatOne : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }

            [JobPayloadFormatDeclaration(130, "format-two")]
            public sealed class FormatTwo : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }
            """
        );

        Assert.Equal(2, Of(result, "ACTA0131").Length);
    }

    [Fact]
    public void Payload_format_not_implementing_serializer_errors_ACTA0131()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            [JobPayloadFormatDeclaration(130, "my-format")]
            public sealed class MyFormat
            {
            }
            """
        );

        Assert.Single(Of(result, "ACTA0131"));
    }

    [Fact]
    public void Valid_payload_format_declaration_produces_no_diagnostics()
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            [JobPayloadFormatDeclaration(130, "json-gzip")]
            public sealed class JsonGzip : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }
            """
        );

        Assert.Empty(result.Diagnostics);
    }

    // ACTA0132: invalid [Job] payload-format usage

    [Fact]
    public void Format_shorthand_is_valid_no_diagnostics()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);
            public sealed record Output(int Value);

            public static class Handler
            {
                [Job("echo", Format = "json")]
                public static System.Threading.Tasks.Task<Output> Handle(Input input) => null!;
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0132"));
    }

    [Fact]
    public void Asymmetric_input_and_result_formats_are_valid_no_diagnostics()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Output(int Value);

            public static class Handler
            {
                [Job("echo", InputFormat = "bytes", ResultFormat = "json")]
                public static System.Threading.Tasks.Task<Output> Handle(byte[] input) => null!;
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0132"));
    }

    [Fact]
    public void Format_combined_with_input_format_errors_ACTA0132()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);
            public sealed record Output(int Value);

            public static class Handler
            {
                [Job("echo", Format = "json", InputFormat = "bytes")]
                public static System.Threading.Tasks.Task<Output> Handle(Input input) => null!;
            }
            """
        );

        Assert.Single(Of(result, "ACTA0132"));
    }

    [Fact]
    public void Format_combined_with_result_format_errors_ACTA0132()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);
            public sealed record Output(int Value);

            public static class Handler
            {
                [Job("echo", Format = "json", ResultFormat = "bytes")]
                public static System.Threading.Tasks.Task<Output> Handle(Input input) => null!;
            }
            """
        );

        Assert.Single(Of(result, "ACTA0132"));
    }

    [Fact]
    public void Result_format_on_void_handler_errors_ACTA0132()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);

            public static class Handler
            {
                [Job("echo", ResultFormat = "json")]
                public static System.Threading.Tasks.Task Handle(Input input) => null!;
            }
            """
        );

        Assert.Single(Of(result, "ACTA0132"));
    }

    [Fact]
    public void Unknown_format_name_errors_ACTA0132()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);
            public sealed record Output(int Value);

            public static class Handler
            {
                [Job("echo", InputFormat = "made-up")]
                public static System.Threading.Tasks.Task<Output> Handle(Input input) => null!;
            }
            """
        );

        Assert.Single(Of(result, "ACTA0132"));
    }

    [Fact]
    public void Declared_custom_format_name_is_valid_no_diagnostics()
    {
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public sealed record Input(int Value);
            public sealed record Output(int Value);

            [JobPayloadFormatDeclaration(130, "json-gzip")]
            public sealed class JsonGzip : IJobPayloadSerializer
            {
                {{SerializerBody}}
            }

            public static class Handler
            {
                [Job("echo", Format = "json-gzip")]
                public static System.Threading.Tasks.Task<Output> Handle(Input input) => null!;
            }
            """
        );

        Assert.Empty(Of(result, "ACTA0132"));
    }

    // ACTA0106: contract member name collision (separators removed, case-insensitive)

    [Fact]
    public void Contract_member_collision_warns_ACTA0106()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handlers
            {
                [Job("send-mail")]
                public static void A() { }

                [Job("sendmail")]
                public static void B() { }
            }
            """,
            rootNamespace: "GenTests"
        );

        var warnings = Of(result, "ACTA0106");
        Assert.Equal(2, warnings.Length);
        Assert.All(warnings, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
    }

    // A valid job name compiles without a warning whatever identifier it maps to. A shared one,
    // `Descriptors`, the manifest type's name, or an object member loses its contract member to
    // ACTA0106; one named like a type the manifest uses keeps it.
    [Theory]
    [InlineData("send.mail,send-mail", 2)]
    [InlineData("descriptors", 1)]
    [InlineData("gen-tests-jobs", 1)]
    [InlineData("to-string", 1)]
    [InlineData("immutable-array", 0)]
    [InlineData("generated-handler-dispatch", 0)]
    [InlineData("job-priority-code", 0)]
    [InlineData("event-recording-code", 0)]
    [InlineData("misfire-strategy-code", 0)]
    [InlineData("job-descriptor", 0)]
    public void Valid_job_names_compile_cleanly_and_warn_ACTA0106_on_a_collision(string jobNames, int collisions)
    {
        var names = jobNames.Split(',');
        var handlers = string.Concat(
            names.Select((name, i) => $"[Job(\"{name}\")] [Schedule(\"tick\", \"0 * * * *\")] public static void Run{i}() {{ }}\n")
        );
        var result = RunGenerator(
            $$"""
            using Acta;
            namespace GenTests;

            public static class Handlers
            {
                {{handlers}}
            }
            """,
            "GenTests",
            out var compilation
        );

        AssertCompilesCleanly(compilation);
        Assert.Equal(collisions, Of(result, "ACTA0106").Length);
    }

    // The generated file names framework types in full, so the application's own types of the same
    // name in the root namespace never stand in for them.
    [Fact]
    public void Root_namespace_types_named_like_framework_types_compile_cleanly()
    {
        RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed class JobContext { }
            public sealed class JobPayload { }
            public sealed class JobHandlerOutput { }
            public sealed class IJobPayloadSerializer { }
            public sealed class IServiceProvider { }
            public sealed class CancellationToken { }
            public sealed class ValueTask { }
            public sealed class ActivatorUtilities { }
            public sealed class InvalidOperationException { }
            public sealed class ObjectDisposedException { }
            public sealed class HandlerActivationException { }

            public sealed record Greeting(string Name);

            public sealed class Handler
            {
                [Job("greet")]
                public System.Threading.Tasks.Task<string> Run(Greeting input, Acta.JobContext ctx, System.Threading.CancellationToken ct) =>
                    System.Threading.Tasks.Task.FromResult(input.Name);
            }
            """,
            "GenTests",
            out var compilation
        );

        AssertCompilesCleanly(compilation);
    }

    // Roslyn names a method declared `@event` as `event`; the generated call writes the @ back, for a static or an
    // instance handler, for `await`, which the async invoker would otherwise read as the operator, and for a keyword
    // segment of the root namespace.
    [Theory]
    [InlineData("static", "GenTests")]
    [InlineData("", "GenTests")]
    [InlineData("", "GenTests.@event")]
    public void Keyword_named_handlers_compile_cleanly(string modifier, string sourceNamespace)
    {
        var result = RunGenerator(
            $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using Acta;
            namespace {{sourceNamespace}};

            #pragma warning disable CS8981
            public sealed record @class(int @int);
            #pragma warning restore CS8981

            public {{modifier}} class Handlers
            {
                [Job("do-work")]
                public {{modifier}} Task @event(@class @in, JobContext @ref, CancellationToken @checked) => Task.CompletedTask;

                [Job("do-more")]
                public {{modifier}} Task<@class> await(CancellationToken @checked) => Task.FromResult(new @class(1));
            }
            """,
            sourceNamespace.Replace("@", "", StringComparison.Ordinal),
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        Assert.Single(result.GeneratedTrees);
        AssertCompilesCleanly(compilation);
    }

    internal static void AssertCompilesCleanly(Compilation compilation) =>
        Assert.Empty(
            compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity >= DiagnosticSeverity.Warning)
        );

    // MisfireStrategy default: an unset [Schedule] misfire emits CatchUpOnce, as the attribute's own default reads.

    [Fact]
    public void Schedule_without_Misfire_defaults_to_CatchUpOnce()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("daily-report")]
                [Schedule("nightly", "0 0 * * *")]
                public static void Run() { }
            }
            """
        );

        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("MisfireStrategy: global::Acta.MisfireStrategy.CatchUpOnce", manifest);
        Assert.DoesNotContain("MisfireStrategy.Skip", manifest);
    }

    [Fact]
    public void Schedule_without_TimeZone_emits_UTC()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("daily-report")]
                [Schedule("nightly", "0 0 * * *")]
                public static void Run() { }
            }
            """
        );

        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("TimeZoneId: \"UTC\"", manifest);
    }

    [Fact]
    public void Schedule_with_a_named_strategy_emits_it()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("catch-up-job")]
                [Schedule("nightly", "0 0 * * *", MisfireStrategy = MisfireStrategy.CatchUpAll)]
                public static void Run() { }
            }
            """
        );

        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("MisfireStrategy: global::Acta.MisfireStrategy.CatchUpAll", manifest);
    }

    // Deadline policy: [Job] Deadline and DeadlineBehavior flow through to the emitted descriptor

    [Fact]
    public void Deadline_and_behavior_are_emitted_in_descriptor()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("deadline-gen-probe", Deadline = "5h", DeadlineBehavior = DeadlineBehavior.Advisory)]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("DeadlineSeconds = 18000,", manifest);
        Assert.Contains("DeadlineBehavior = (global::Acta.DeadlineBehavior)20,", manifest);
    }

    [Fact]
    public void Default_Strict_behavior_is_not_emitted_when_no_deadline_is_set()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handler
            {
                [Job("no-deadline-probe")]
                public static void Run() { }
            }
            """
        );

        Assert.Empty(result.Diagnostics);
        var manifest = Assert.Single(result.GeneratedTrees).ToString();
        Assert.DoesNotContain("DeadlineSeconds", manifest);
        Assert.DoesNotContain("DeadlineBehavior", manifest);
    }
}

/// <summary>
/// Minimal options provider so tests can set <c>build_property.RootNamespace</c>.
/// </summary>
internal sealed class TestConfigOptionsProvider(string? rootNamespace, string? enableAotAnalyzer = null) : AnalyzerConfigOptionsProvider
{
    public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(rootNamespace, enableAotAnalyzer);

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;

    private sealed class Options(string? rootNamespace, string? enableAotAnalyzer) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            var found = key switch
            {
                "build_property.RootNamespace" => rootNamespace,
                "build_property.EnableAotAnalyzer" => enableAotAnalyzer,
                _ => null,
            };
            value = found!;
            return found is not null;
        }
    }
}
