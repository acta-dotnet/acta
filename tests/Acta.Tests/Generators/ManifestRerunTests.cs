using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Acta.Tests.Generators.ManifestGeneratorDiagnosticTests;

namespace Acta.Tests.Generators;

/// <summary>Which edits of a project run the manifest's output again.</summary>
public sealed class ManifestRerunTests
{
    private const string Handlers = """
        using Acta;
        namespace GenTests;

        internal static class Handler
        {
            [Job("charge")]
            public static void Charge(Order order, string? note, int? tip) { }

            [Job("sync")]
            [Schedule("nightly", "1h", Environments = new[] { "staging", "production" })]
            public static void Sync() { }

            [Job("broken", MaxAttempts = 0)]
            public static Order Broken(Order order) => order;
        }
        """;

    private const string Inputs = """
        namespace GenTests;
        public record Order(int Id);
        """;

    private static CSharpCompilation Project() => Compile(Handlers).AddSyntaxTrees(CSharpSyntaxTree.ParseText(Inputs, path: "Inputs.cs"));

    [Fact]
    public void An_unrelated_edit_leaves_the_manifest_cached() =>
        GeneratorRerun.AssertNoOutputReruns(new ActaManifestGenerator(), Project());

    [Theory]
    // One item of a schedule's list.
    [InlineData("\"production\"", "\"live\"")]
    // Where the invalid job stands, and nothing the manifest holds.
    [InlineData("internal static class Handler", "\ninternal static class Handler")]
    // A parameter's type, in a file that holds no job: whether it accepts null, then whether other assemblies see it.
    [InlineData("public record Order", "public record struct Order")]
    [InlineData("public record Order", "internal record Order")]
    public void An_edit_that_changes_the_output_runs_it_again(string written, string rewritten)
    {
        var ct = TestContext.Current.CancellationToken;
        var project = Project();
        var file = project.SyntaxTrees.Single(tree => tree.ToString().Contains(written, StringComparison.Ordinal));
        var edited = project.ReplaceSyntaxTree(
            file,
            CSharpSyntaxTree.ParseText(
                file.ToString().Replace(written, rewritten, StringComparison.Ordinal),
                path: file.FilePath,
                cancellationToken: ct
            )
        );
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new ActaManifestGenerator());

        driver = driver.RunGenerators(project, ct);
        var first = Output(driver);
        var rerun = Output(driver.RunGenerators(edited, ct));

        Assert.NotEqual(first, rerun);
        Assert.Equal(Output(CSharpGeneratorDriver.Create(new ActaManifestGenerator()).RunGenerators(edited, ct)), rerun);
    }

    /// <summary>The files a run generated and what it reported, each with its place.</summary>
    private static string Output(GeneratorDriver driver)
    {
        var result = driver.GetRunResult();
        Assert.Null(result.Results.Single().Exception);
        return string.Join(
            "\n",
            result.GeneratedTrees.Select(tree => tree.ToString()).Concat(result.Diagnostics.Select(diagnostic => diagnostic.ToString()))
        );
    }
}
