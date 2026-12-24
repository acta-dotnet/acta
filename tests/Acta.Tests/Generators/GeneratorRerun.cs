using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>Runs a generator, then runs it again after an edit to a file it does not read.</summary>
internal static class GeneratorRerun
{
    /// <summary>Asserts the second run ran no source output again: the values the outputs read compare equal to the first run's.</summary>
    public static void AssertNoOutputReruns(IIncrementalGenerator generator, Compilation compilation, params AdditionalText[] files)
    {
        var ct = TestContext.Current.CancellationToken;
        var options = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        var unrelated = CSharpSyntaxTree.ParseText("namespace Unrelated { public static class Other { } }", options, cancellationToken: ct);
        var edited = CSharpSyntaxTree.ParseText(
            "namespace Unrelated { public static class Other { public const int Edited = 1; } }",
            options,
            cancellationToken: ct
        );
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator.AsSourceGenerator()],
            files,
            parseOptions: options,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true)
        );

        driver = driver.RunGenerators(compilation.AddSyntaxTrees(unrelated), ct);
        driver = driver.RunGenerators(compilation.AddSyntaxTrees(edited), ct);

        var result = driver.GetRunResult().Results.Single();
        var reasons = result
            .TrackedOutputSteps.SelectMany(steps => steps.Value)
            .SelectMany(step => step.Outputs)
            .Select(output => output.Reason)
            .ToArray();
        Assert.NotEmpty(result.GeneratedSources);
        Assert.NotEmpty(reasons);
        Assert.All(reasons, reason => Assert.Equal(IncrementalStepRunReason.Cached, reason));
    }
}
