using Xunit;
using static Acta.Tests.Generators.ManifestGeneratorDiagnosticTests;

namespace Acta.Tests.Generators;

/// <summary>
/// The namespace a project's jobs run in is a compile-time fact: <c>[assembly: JobNamespace]</c> names it, or it is
/// <c>"default"</c>; the manifest is named for it and carries it, every generated call carries it, and the manifest
/// registers itself from a module initializer so an input finds its job with no registration call.
/// </summary>
public sealed class ManifestNamespaceTests
{
    private const string Handler = """
        using Acta;
        namespace GenTests;

        public sealed record ShipOrder(int OrderId);

        public static class Shipping
        {
            [Job("ship-order")]
            public static void Ship(ShipOrder order) { }
        }
        """;

    /// <summary>The handler in a project that declares <paramref name="name"/> as its namespace.</summary>
    private static string Declaring(string name) =>
        Handler.Replace("namespace GenTests;", $"[assembly: JobNamespace(\"{name}\")]\nnamespace GenTests;");

    [Fact]
    public void A_declared_namespace_names_the_manifest_and_rides_every_call()
    {
        var result = RunGenerator(Declaring("orders.eu-west"), "GenTests", out var compilation);

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        var manifest = Assert.Single(result.GeneratedTrees);
        Assert.EndsWith("OrdersEuWestJobs.g.cs", manifest.FilePath, StringComparison.Ordinal);
        var source = manifest.ToString();
        Assert.Contains("public sealed class OrdersEuWestJobs : global::Acta.IJobManifest", source);
        Assert.Contains("JobNamespace: \"orders.eu-west\",", source);
        Assert.Contains("(\"orders.eu-west\", \"ship-order\", global::Acta.JobPayloadFormat.Json), order);", source);
    }

    [Fact]
    public void A_project_that_declares_none_keeps_its_area_name_and_runs_in_default()
    {
        var source = Assert.Single(RunGenerator(Handler, "GenTests").GeneratedTrees).ToString();

        Assert.Contains("public sealed class GenTestsJobs : global::Acta.IJobManifest", source);
        Assert.Contains("JobNamespace: \"default\",", source);
    }

    [Fact]
    public void A_declared_namespace_is_trimmed_and_lowercased_as_the_runtime_stores_it()
    {
        var source = Assert.Single(RunGenerator(Declaring(" Payments "), "GenTests").GeneratedTrees).ToString();

        Assert.Contains("public sealed class PaymentsJobs", source);
        Assert.Contains("JobNamespace: \"payments\",", source);
    }

    // A name already ending in "Jobs" takes "Manifest", as an area of that shape does.
    [Theory]
    [InlineData("payments", "PaymentsJobs")]
    [InlineData("orders.eu-west", "OrdersEuWestJobs")]
    [InlineData("child-jobs", "ChildJobsManifest")]
    public void The_manifest_is_named_for_its_namespace(string jobNamespace, string typeName) =>
        Assert.Contains(
            $"public sealed class {typeName} :",
            Assert.Single(RunGenerator(Declaring(jobNamespace), "GenTests").GeneratedTrees).ToString()
        );

    // Any segment of the type's own namespace would shadow a type of the same name, as the area rule already guards.
    [Theory]
    [InlineData("Shop.PaymentsJobs")]
    [InlineData("Shop.PaymentsJobs.Worker")]
    public void A_manifest_name_equal_to_a_segment_of_its_namespace_takes_the_manifest_suffix(string rootNamespace)
    {
        var result = RunGenerator(
            Declaring("payments").Replace("namespace GenTests;", $"namespace {rootNamespace};"),
            rootNamespace,
            out var compilation
        );

        AssertCompilesCleanly(compilation);
        Assert.Contains("public sealed class PaymentsJobsManifest", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Theory]
    [InlineData("sys")]
    [InlineData("sys.payments")]
    [InlineData("payments_v2")]
    [InlineData("9-lives")]
    [InlineData("payments-")]
    [InlineData("")]
    [InlineData("a2345678901234567890123456789012345678901234567890123456789012345")]
    public void A_namespace_no_worker_could_run_in_errors_ACTA0153_and_generates_no_manifest(string name)
    {
        var result = RunGenerator(Declaring(name), "GenTests");

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(("ACTA0153", Microsoft.CodeAnalysis.DiagnosticSeverity.Error), (diagnostic.Id, diagnostic.Severity));
        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void The_manifest_registers_itself_from_a_module_initializer()
    {
        var source = Assert.Single(RunGenerator(Handler, "GenTests").GeneratedTrees).ToString();

        // Both sides to one line ending: this file's own differ by checkout.
        Assert.Contains(
            """
            file static class GeneratedManifestRegistration
            {
                [global::System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Register() => global::Acta.JobManifestRegistry.Register<global::GenTests.GenTestsJobs>();
            }
            """.ReplaceLineEndings("\n"),
            source.ReplaceLineEndings("\n"),
            StringComparison.Ordinal
        );
    }

    // The framework's own jobs run in every worker's namespace, not in the one its manifest declares.
    [Fact]
    public void The_framework_manifest_registers_in_no_namespace()
    {
        var source = Assert
            .Single(RunGenerator(Handler.Replace("namespace GenTests;", "namespace Acta;"), "Acta").GeneratedTrees)
            .ToString();

        Assert.DoesNotContain("ModuleInitializer", source, StringComparison.Ordinal);
    }
}
