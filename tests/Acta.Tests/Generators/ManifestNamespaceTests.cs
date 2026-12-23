using Xunit;
using static Acta.Tests.Generators.ManifestGeneratorDiagnosticTests;

namespace Acta.Tests.Generators;

/// <summary>
/// The namespace a project's jobs run in is a compile-time fact that <c>[assembly: JobNamespace]</c> names, and a project
/// with jobs declares it; the manifest is named for it and carries it, every generated call carries it, and the manifest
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

    [Fact]
    public void A_declared_namespace_names_the_manifest_and_rides_every_call()
    {
        var result = RunGenerator(Handler, "GenTests", out var compilation, jobNamespace: "orders.eu-west");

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
    public void A_project_with_jobs_that_declares_no_namespace_errors_ACTA0154_and_generates_no_manifest()
    {
        var result = RunGenerator(Handler, "GenTests", jobNamespace: null);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(("ACTA0154", Microsoft.CodeAnalysis.DiagnosticSeverity.Error), (diagnostic.Id, diagnostic.Severity));
        Assert.Equal(
            "This project has jobs and declares no namespace. Add [assembly: JobNamespace(\"...\")] with the name its jobs are stored under. "
                + "The name also names the class generated for the worker: \"shipping\" gives ShippingJobs, for AddWorker<ShippingJobs>().",
            diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
        );
        Assert.Empty(result.GeneratedTrees);
    }

    // The manifest is a class of the root namespace, so a handler class named like it is a second definition. The compiler
    // alone reports that as CS0101 in the generated file.
    [Theory]
    [InlineData("public static class ShippingJobs", "shipping", "ShippingJobs", ", for example to `ShippingHandlers`")]
    [InlineData("public static partial class TestJobsManifest", "test-jobs", "TestJobsManifest", "")]
    public void A_type_named_like_the_generated_manifest_errors_ACTA0159_at_the_type(
        string declaration,
        string jobNamespace,
        string typeName,
        string hint
    )
    {
        var source = Handler.Replace("public static class Shipping", declaration);

        var result = RunGenerator(source, "GenTests", jobNamespace: jobNamespace);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(("ACTA0159", Microsoft.CodeAnalysis.DiagnosticSeverity.Error), (diagnostic.Id, diagnostic.Severity));
        Assert.Equal(
            $"`{typeName}` is the name of the class Acta generates for the namespace \"{jobNamespace}\", the one "
                + $"`AddWorker<{typeName}>()` takes. Rename this type{hint}.",
            diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
        );
        Assert.Equal(typeName, source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
        Assert.Empty(result.GeneratedTrees);
    }

    // Any type of the root namespace takes the name, a record as much as a class.
    [Fact]
    public void A_record_named_like_the_generated_manifest_errors_ACTA0159()
    {
        var source = Handler.Replace(
            "public sealed record ShipOrder(int OrderId);",
            "public sealed record ShipOrder(int OrderId);\npublic sealed record ShippingJobs(int Count);"
        );

        var result = RunGenerator(source, "GenTests", jobNamespace: "shipping");

        Assert.Equal("ACTA0159", Assert.Single(result.Diagnostics).Id);
    }

    // The same name in another C# namespace, or nested in a type, is another type: the manifest is generated beside it.
    [Theory]
    [InlineData("namespace GenTests.Handlers;", "public static class ShippingJobs")]
    [InlineData(
        "namespace GenTests;",
        "public static class Outer { public sealed record ShippingJobs(int Count); } public static class Shipping"
    )]
    public void The_manifest_name_elsewhere_than_the_root_namespace_is_no_clash(string csharpNamespace, string declaration)
    {
        var source = Handler.Replace("namespace GenTests;", csharpNamespace).Replace("public static class Shipping", declaration);

        var result = RunGenerator(source, "GenTests", out var compilation, jobNamespace: "shipping");

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        Assert.EndsWith("ShippingJobs.g.cs", Assert.Single(result.GeneratedTrees).FilePath, StringComparison.Ordinal);
    }

    // One diagnostic for the project, on the [Job] declared first, whatever the jobs' names.
    [Fact]
    public void ACTA0154_is_reported_once_at_the_first_declared_job()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public static class Handlers
            {
                [Job("zeta")]
                public static void Zeta() { }

                [Job("alpha")]
                public static void Alpha() { }
            }
            """,
            "GenTests",
            jobNamespace: null
        );

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ACTA0154", diagnostic.Id);
        Assert.Equal(
            "Zeta",
            diagnostic.Location.SourceTree!.GetText(TestContext.Current.CancellationToken).ToString(diagnostic.Location.SourceSpan)
        );
    }

    [Fact]
    public void A_project_with_no_job_and_no_namespace_reports_nothing()
    {
        var result = RunGenerator(
            """
            namespace GenTests;

            public static class Shipping
            {
                public static void Ship() { }
            }
            """,
            "GenTests",
            jobNamespace: null
        );

        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void A_declared_namespace_is_trimmed_and_lowercased_as_the_runtime_stores_it()
    {
        var source = Assert.Single(RunGenerator(Handler, "GenTests", jobNamespace: " Payments ").GeneratedTrees).ToString();

        Assert.Contains("public sealed class PaymentsJobs", source);
        Assert.Contains("JobNamespace: \"payments\",", source);
    }

    // A name already ending in "Jobs" takes "Manifest" in place of "Jobs".
    [Theory]
    [InlineData("payments", "PaymentsJobs")]
    [InlineData("orders.eu-west", "OrdersEuWestJobs")]
    [InlineData("child-jobs", "ChildJobsManifest")]
    [InlineData("default", "DefaultJobs")]
    public void The_manifest_is_named_for_its_namespace(string jobNamespace, string typeName) =>
        Assert.Contains(
            $"public sealed class {typeName} :",
            Assert.Single(RunGenerator(Handler, "GenTests", jobNamespace: jobNamespace).GeneratedTrees).ToString()
        );

    // Any segment of the type's own namespace would shadow a type of the same name.
    [Theory]
    [InlineData("Shop.PaymentsJobs")]
    [InlineData("Shop.PaymentsJobs.Worker")]
    public void A_manifest_name_equal_to_a_segment_of_its_namespace_takes_the_manifest_suffix(string rootNamespace)
    {
        var result = RunGenerator(
            Handler.Replace("namespace GenTests;", $"namespace {rootNamespace};"),
            rootNamespace,
            out var compilation,
            jobNamespace: "payments"
        );

        AssertCompilesCleanly(compilation);
        Assert.Contains("public sealed class PaymentsJobsManifest", Assert.Single(result.GeneratedTrees).ToString());
    }

    // A project's name need not be an identifier: each segment of the generated namespace is spelled as one.
    [Theory]
    [InlineData("order-service", "order_service")]
    [InlineData("Shop.order-service.2go.event", "Shop.order_service._2go.@event")]
    [InlineData("Shop.@event", "Shop.@event")]
    public void A_root_namespace_that_is_no_identifier_is_written_as_one(string rootNamespace, string written)
    {
        var result = RunGenerator(
            Handler.Replace("namespace GenTests;", $"namespace {written};"),
            rootNamespace,
            out var compilation,
            jobNamespace: "payments"
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        Assert.Contains($"namespace {written};", Assert.Single(result.GeneratedTrees).ToString());
    }

    // The manifest's name is still reported as taken where the root namespace had to be spelled anew.
    [Fact]
    public void A_type_named_like_the_manifest_errors_ACTA0159_under_a_root_namespace_that_is_no_identifier()
    {
        var source = Handler
            .Replace("namespace GenTests;", "namespace order_service;")
            .Replace("public static class Shipping", "public static class ShippingJobs");

        var result = RunGenerator(source, "order-service", jobNamespace: "shipping");

        Assert.Equal("ACTA0159", Assert.Single(result.Diagnostics).Id);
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
        var result = RunGenerator(Handler, "GenTests", jobNamespace: name);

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

    // The framework's own jobs run in every worker's namespace, not in one its manifest declares, and the engine alone
    // starts them: its assembly declares no namespace, and its manifest is internal, has no call and registers nowhere.
    [Fact]
    public void The_framework_manifest_is_internal_has_no_calls_and_registers_in_no_namespace()
    {
        var result = RunGenerator(
            Handler.Replace("namespace GenTests;", "namespace Acta;"),
            "Acta",
            jobNamespace: null,
            assemblyName: "Acta"
        );

        Assert.Empty(result.Diagnostics);
        var source = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("internal sealed class ActaJobs : global::Acta.IJobManifest", source);
        Assert.DoesNotContain("global::Acta.JobCall<", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ModuleInitializer", source, StringComparison.Ordinal);
    }

    // The framework is the assembly named Acta. A project that only sets its RootNamespace to Acta declares its namespace,
    // registers its manifest and may not name a job `sys.`, as any user's project.
    [Fact]
    public void A_user_project_whose_root_namespace_is_Acta_is_no_framework_assembly()
    {
        var source = Handler.Replace("namespace GenTests;", "namespace Acta;");

        var undeclared = RunGenerator(source, "Acta", jobNamespace: null);
        var declared = RunGenerator(source, "Acta", jobNamespace: "billing");
        var reserved = RunGenerator(source.Replace("ship-order", "sys.ship-order"), "Acta", jobNamespace: "billing");

        Assert.Equal("ACTA0154", Assert.Single(undeclared.Diagnostics).Id);
        Assert.Empty(declared.Diagnostics);
        Assert.Contains("ModuleInitializer", Assert.Single(declared.GeneratedTrees).ToString(), StringComparison.Ordinal);
        Assert.Contains(reserved.Diagnostics, d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    }
}
