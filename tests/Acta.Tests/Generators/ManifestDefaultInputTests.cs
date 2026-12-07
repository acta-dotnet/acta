using Microsoft.CodeAnalysis;
using Xunit;
using static Acta.Tests.Generators.ManifestGeneratorDiagnosticTests;

namespace Acta.Tests.Generators;

/// <summary>
/// Verifies that <c>ActaManifestGenerator</c> emits <c>CreateDefaultInput</c> and <c>SerializeInput</c> for every
/// unscheduled single-input job whose input compiles under <c>new T()</c>, skips inputs that cannot be
/// default-constructed without breaking compilation, and reports <c>ACTA0123</c> for <c>[Schedule]</c> on
/// <c>required</c>-member inputs.
/// </summary>
public sealed class ManifestDefaultInputTests
{
    [Fact]
    public void Unscheduled_default_constructible_inputs_emit_CreateDefaultInput_and_SerializeInput_and_compile()
    {
        var result = RunGenerator(
            """
            using System;
            using System.Diagnostics.CodeAnalysis;
            using Acta;

            namespace GenTests;

            public sealed record DefaultRecord { public int BatchSize { get; init; } = 50; }
            public readonly record struct DefaultStruct(int Count);
            public enum SyncMode { Fast = 0, Full = 1 }
            public sealed class SetsRequiredInput
            {
                public required string Tag { get; init; }

                [SetsRequiredMembers]
                public SetsRequiredInput() => Tag = "default";
            }

            public static class Handlers
            {
                [Job("from-record")]
                public static void FromRecord(DefaultRecord input) { }

                [Job("from-struct")]
                public static void FromStruct(DefaultStruct input) { }

                [Job("from-enum")]
                public static void FromEnum(SyncMode input) { }

                [Job("from-bytes")]
                public static void FromBytes(ReadOnlyMemory<byte> input) { }

                [Job("from-sets-required")]
                public static void FromSetsRequired(SetsRequiredInput input) { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertNoCompilerErrors(compilation);

        var manifest = GeneratedManifestText(result);
        Assert.Contains("CreateDefaultInput = static () => new global::GenTests.DefaultRecord()", manifest, StringComparison.Ordinal);
        Assert.Contains("CreateDefaultInput = static () => new global::GenTests.DefaultStruct()", manifest, StringComparison.Ordinal);
        Assert.Contains("CreateDefaultInput = static () => new global::GenTests.SyncMode()", manifest, StringComparison.Ordinal);
        Assert.Contains("CreateDefaultInput = static () => new global::System.ReadOnlyMemory<byte>()", manifest, StringComparison.Ordinal);
        Assert.Contains("CreateDefaultInput = static () => new global::GenTests.SetsRequiredInput()", manifest, StringComparison.Ordinal);
        Assert.Contains("SerializeInput_", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Unscheduled_non_constructible_or_none_format_inputs_omit_CreateDefaultInput_and_compile()
    {
        var result = RunGenerator(
            """
            using System;
            using System.Diagnostics.CodeAnalysis;
            using Acta;

            namespace GenTests;

            public sealed record PositionalInput(string Id);
            public sealed class RequiredClassInput { public required string Id { get; init; } }
            public readonly struct RequiredStructInput { public required int Count { get; init; } }
            public sealed record MarkerInput;
            public sealed class PrivateCtorInput { public int Value { get; init; } private PrivateCtorInput() { } }
            public sealed class ObsoleteErrorCtorInput
            {
                public int Value { get; init; }

                [Obsolete("do not call", error: true)]
                public ObsoleteErrorCtorInput() { }
            }

            public static class Handlers
            {
                [Job("positional")]
                public static void Positional(PositionalInput input) { }

                [Job("required-class")]
                public static void RequiredClass(RequiredClassInput input) { }

                [Job("required-struct")]
                public static void RequiredStruct(RequiredStructInput input) { }

                [Job("string-input")]
                public static void StringInput(string input) { }

                [Job("byte-array")]
                public static void ByteArray(byte[] input) { }

                [Job("nullable-value")]
                public static void NullableValue(int? input) { }

                [Job("tuple-input")]
                public static void TupleInput((int A, string B) input) { }

                [Job("multi-args")]
                public static void MultiArgs(string a, int b) { }

                [Job("zero-input")]
                public static void ZeroInput() { }

                [Job("marker-input")]
                public static void Marker(MarkerInput input) { }

                [Job("private-ctor")]
                public static void PrivateCtor(PrivateCtorInput input) { }

                [Job("obsolete-ctor")]
                public static void ObsoleteCtor(ObsoleteErrorCtorInput input) { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertNoCompilerErrors(compilation);

        var manifest = GeneratedManifestText(result);
        Assert.DoesNotContain("CreateDefaultInput", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("SerializeInput_", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Unscheduled_obsolete_or_experimental_ctor_omits_CreateDefaultInput_with_zero_warnings()
    {
        var result = RunGenerator(
            """
            using System;
            using System.Diagnostics.CodeAnalysis;
            using Acta;

            namespace GenTests;

            public sealed class ObsoleteWarningCtorInput
            {
                public int Value { get; init; }

                [Obsolete("use factory")]
                public ObsoleteWarningCtorInput() { }
            }

            public sealed class ExperimentalCtorInput
            {
                public int Value { get; init; }

                [Experimental("TEST001")]
                public ExperimentalCtorInput() { }
            }

            public static class Handlers
            {
                [Job("obsolete-warning-ctor")]
                public static void ObsoleteWarningCtor(ObsoleteWarningCtorInput input) { }

                [Job("experimental-ctor")]
                public static void ExperimentalCtor(ExperimentalCtorInput input) { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertNoCompilerErrorsOrWarnings(compilation);

        var manifest = GeneratedManifestText(result);
        Assert.DoesNotContain("CreateDefaultInput", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("SerializeInput_", manifest, StringComparison.Ordinal);
    }

    [Fact]
    public void Attribute_schedule_on_required_member_input_reports_ACTA0123()
    {
        var result = RunGenerator(
            """
            using Acta;

            namespace GenTests;

            public sealed class RequiredInput { public required string Id { get; init; } }

            public static class Handlers
            {
                [Job("bad-scheduled")]
                [Schedule("nightly", "0 0 * * *")]
                public static void Run(RequiredInput input) { }
            }
            """,
            "GenTests",
            out _
        );

        var diagnostic = Assert.Single(result.Diagnostics, d => d.Id == "ACTA0123");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void Cross_assembly_internal_parameterless_ctor_omits_CreateDefaultInput_and_compiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var externalSource = """
            namespace ExternalContracts;
            public sealed class InternalCtorDto
            {
                public int Value { get; init; }
                internal InternalCtorDto() { }
            }
            """;
        var referencePaths = new HashSet<string>(
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator),
            StringComparer.OrdinalIgnoreCase
        )
        {
            typeof(JobAttribute).Assembly.Location,
        };
        var externalCompilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "ExternalContractsAssembly",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(externalSource, cancellationToken: ct)],
            referencePaths.Select(p => MetadataReference.CreateFromFile(p)),
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var pe = new MemoryStream();
        Assert.True(externalCompilation.Emit(pe, cancellationToken: ct).Success);
        pe.Position = 0;

        var source = """
            using Acta;
            using ExternalContracts;
            namespace GenTests;

            public static class Handlers
            {
                [Job("ext-internal")]
                public static void Run(InternalCtorDto input) { }
            }
            """;
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            GenTestsAssembly,
            [
                Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source, path: "Source.cs", cancellationToken: ct),
                Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                    "[assembly: global::Acta.JobNamespace(\"gen-tests\")]",
                    cancellationToken: ct
                ),
            ],
            referencePaths.Select(p => MetadataReference.CreateFromFile(p)).Append(MetadataReference.CreateFromStream(pe)),
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        var driver = Microsoft
            .CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(generators: [new Acta.Generators.ActaManifestGenerator().AsSourceGenerator()])
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, ct);
        Microsoft
            .CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(generators: [new Acta.Generators.DurableNameGenerator().AsSourceGenerator()])
            .RunGeneratorsAndUpdateCompilation(output, out output, out _, ct);

        var result = driver.GetRunResult();
        Assert.Empty(result.Diagnostics);
        AssertNoCompilerErrors(output);

        var manifest = GeneratedManifestText(result);
        Assert.DoesNotContain("CreateDefaultInput", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("SerializeInput_", manifest, StringComparison.Ordinal);
    }

    private static string GeneratedManifestText(GeneratorDriverRunResult result) =>
        result.GeneratedTrees.Single(t => t.FilePath.EndsWith("Jobs.g.cs", StringComparison.Ordinal)).GetText().ToString();

    private static void AssertNoCompilerErrors(Compilation compilation)
    {
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.Empty(errors);
    }

    private static void AssertNoCompilerErrorsOrWarnings(Compilation compilation)
    {
        var diagnostics = compilation
            .GetDiagnostics()
            .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .ToArray();
        Assert.Empty(diagnostics);
    }
}
