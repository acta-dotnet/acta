using System.Reflection;
using Acta.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Acta.Tests.Generators.ManifestGeneratorDiagnosticTests;

namespace Acta.Tests.Generators;

/// <summary>
/// <c>[JobNamespace]</c> on a class puts the class's jobs, and its nested classes' jobs, in a namespace of their own, so one
/// project holds several namespaces: one manifest per namespace, each with its own calls, all registered from the
/// project's one module initializer.
/// </summary>
public sealed class ManifestClassNamespaceTests
{
    private const string TwoNamespaces = """
        using Acta;
        namespace GenTests;

        public sealed record ChargeCard(string CardId);
        public sealed record SendPayout(string PayoutId);

        [JobNamespace("cards")]
        public static class CardJobs
        {
            [Job("charge-card")]
            public static void Charge(ChargeCard input) { }
        }

        [JobNamespace("payouts")]
        public sealed class PayoutJobs
        {
            [Job("send-payout")]
            public void Send(SendPayout input) { }
        }
        """;

    [Fact]
    public void Two_classes_in_two_namespaces_make_two_manifests_registered_from_one_module_initializer()
    {
        var result = RunGenerator(TwoNamespaces, "GenTests", out var compilation, jobNamespace: null);

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        Assert.Equal(2, result.GeneratedTrees.Length);
        var cards = Manifest(result, "CardsJobs");
        var payouts = Manifest(result, "PayoutsJobs");
        Assert.Contains("JobNamespace: \"cards\",", cards);
        Assert.Contains("(\"cards\", \"charge-card\", global::Acta.JobPayloadFormat.Json), input);", cards);
        Assert.DoesNotContain("send-payout", cards, StringComparison.Ordinal);
        Assert.Contains("JobNamespace: \"payouts\",", payouts);
        Assert.Contains("(\"payouts\", \"send-payout\", global::Acta.JobPayloadFormat.Json), input);", payouts);
        Assert.DoesNotContain("charge-card", payouts, StringComparison.Ordinal);
        Assert.Contains(
            """
                [global::System.Runtime.CompilerServices.ModuleInitializer]
                internal static void Register()
                {
                    global::Acta.JobManifestRegistry.Register<global::GenTests.CardsJobs>();
                    global::Acta.JobManifestRegistry.Register<global::GenTests.PayoutsJobs>();
                }
            """.ReplaceLineEndings("\n"),
            cards.ReplaceLineEndings("\n"),
            StringComparison.Ordinal
        );
        Assert.DoesNotContain("ModuleInitializer", payouts, StringComparison.Ordinal);
    }

    [Fact]
    public void A_class_namespace_beside_the_assembly_line_takes_the_class_jobs_and_leaves_the_rest_to_the_assembly()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            [JobNamespace("cards")]
            public static class CardJobs
            {
                [Job("charge-card")]
                public static void Charge() { }
            }

            public static class Shipping
            {
                [Job("ship-order")]
                public static void Ship() { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        Assert.Contains("JobName: \"charge-card\",", Manifest(result, "CardsJobs"));
        Assert.Contains("JobName: \"ship-order\",", Manifest(result, "GenTestsJobs"));
        Assert.DoesNotContain("ship-order", Manifest(result, "CardsJobs"), StringComparison.Ordinal);
        Assert.DoesNotContain("charge-card", Manifest(result, "GenTestsJobs"), StringComparison.Ordinal);
        Assert.Equal(2, result.GeneratedTrees.Length);
    }

    [Fact]
    public void A_nested_class_runs_in_its_containing_class_namespace_unless_it_declares_its_own()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            [JobNamespace("cards")]
            public static class CardJobs
            {
                public static class Refunds
                {
                    [Job("refund-card")]
                    public static void Refund() { }
                }

                [JobNamespace("disputes")]
                public static class Disputes
                {
                    [Job("open-dispute")]
                    public static void Open() { }
                }
            }
            """,
            "GenTests",
            out var compilation,
            jobNamespace: null
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        Assert.Contains("JobName: \"refund-card\",", Manifest(result, "CardsJobs"));
        Assert.Contains("JobName: \"open-dispute\",", Manifest(result, "DisputesJobs"));
        Assert.DoesNotContain("open-dispute", Manifest(result, "CardsJobs"), StringComparison.Ordinal);
        Assert.DoesNotContain("refund-card", Manifest(result, "DisputesJobs"), StringComparison.Ordinal);
        Assert.Equal(2, result.GeneratedTrees.Length);
    }

    [Fact]
    public void Classes_that_name_one_namespace_share_its_manifest_and_one_naming_the_assembly_namespace_joins_its_manifest()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            [JobNamespace("cards")]
            public static class CardCharges
            {
                [Job("charge-card")]
                public static void Charge() { }
            }

            [JobNamespace("cards")]
            public static class CardRefunds
            {
                [Job("refund-card")]
                public static void Refund() { }
            }

            [JobNamespace("gen-tests")]
            public static class Shipping
            {
                [Job("ship-order")]
                public static void Ship() { }
            }

            public static class Billing
            {
                [Job("send-invoice")]
                public static void Send() { }
            }
            """,
            "GenTests",
            out var compilation
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        Assert.Equal(2, result.GeneratedTrees.Length);
        var cards = Manifest(result, "CardsJobs");
        var genTests = Manifest(result, "GenTestsJobs");
        Assert.Contains("JobName: \"charge-card\",", cards);
        Assert.Contains("JobName: \"refund-card\",", cards);
        Assert.Contains("JobName: \"ship-order\",", genTests);
        Assert.Contains("JobName: \"send-invoice\",", genTests);
    }

    // One error per class that has jobs and no namespace, at its first [Job], and no manifest for any namespace.
    [Fact]
    public void A_class_without_a_namespace_beside_one_that_declares_one_errors_ACTA0155_once_per_class()
    {
        const string source = """
            using Acta;
            namespace GenTests;

            [JobNamespace("cards")]
            public static class CardJobs
            {
                [Job("charge-card")]
                public static void Charge() { }
            }

            public static class Shipping
            {
                [Job("zeta")]
                public static void Zeta() { }

                [Job("alpha")]
                public static void Alpha() { }
            }

            public static class Billing
            {
                [Job("send-invoice")]
                public static void Send() { }
            }
            """;

        var result = RunGenerator(source, "GenTests", jobNamespace: null);

        Assert.All(result.Diagnostics, d => Assert.Equal(("ACTA0155", DiagnosticSeverity.Error), (d.Id, d.Severity)));
        Assert.Equal(["Send", "Zeta"], result.Diagnostics.Select(d => At(d, source)).Order(StringComparer.Ordinal));
        Assert.Equal(
            "This job's class declares no namespace and the project has no default. Add [JobNamespace(\"...\")] to the class, or [assembly: JobNamespace(\"...\")] for the classes that declare none.",
            result.Diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture)
        );
        Assert.Empty(result.GeneratedTrees);
    }

    // The attribute is not inherited, so a base class's namespace counts as a class's declaration but places no job.
    [Fact]
    public void A_base_class_namespace_is_not_inherited()
    {
        const string source = """
            using Acta;
            namespace GenTests;

            [JobNamespace("cards")]
            public abstract class CardJobsBase { }

            public sealed class CardJobs : CardJobsBase
            {
                [Job("charge-card")]
                public void Charge() { }
            }
            """;

        var result = RunGenerator(source, "GenTests", jobNamespace: null);

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(("ACTA0155", "Charge"), (diagnostic.Id, At(diagnostic, source)));
        Assert.Empty(result.GeneratedTrees);
    }

    // As the assembly's: reported at the attribute, whether or not a job runs in it, and no manifest is generated.
    [Theory]
    [InlineData("[Job(\"charge-card\")] public static void Charge() { }")]
    [InlineData("")]
    public void A_class_namespace_no_worker_could_run_in_errors_ACTA0153_at_its_attribute(string member)
    {
        var source = $$"""
            using Acta;
            namespace GenTests;

            [JobNamespace("cards_v2")]
            public static class CardJobs
            {
                {{member}}
            }

            public static class Shipping
            {
                [Job("ship-order")]
                public static void Ship() { }
            }
            """;

        var result = RunGenerator(source, "GenTests");

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(("ACTA0153", DiagnosticSeverity.Error), (diagnostic.Id, diagnostic.Severity));
        Assert.Equal("JobNamespace(\"cards_v2\")", At(diagnostic, source));
        Assert.StartsWith(
            "`[JobNamespace(\"cards_v2\")]` is not a valid namespace name.",
            diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture),
            StringComparison.Ordinal
        );
        Assert.Empty(result.GeneratedTrees);
    }

    // Manifest names that differ only in case collide as well: the compiler keeps one generated file per name, ignoring case.
    [Theory]
    [InlineData("a-b", "a.b", "ABJobs")]
    [InlineData("a.b", "ab", "ABJobs")]
    public void Two_namespaces_that_give_their_manifests_one_name_error_ACTA0156_at_each_declaration(
        string first,
        string second,
        string typeName
    )
    {
        var source = $$"""
            using Acta;
            namespace GenTests;

            [JobNamespace("{{first}}")]
            public static class FirstJobs
            {
                [Job("first")]
                public static void Run() { }
            }

            [JobNamespace("{{second}}")]
            public static class SecondJobs
            {
                [Job("second")]
                public static void Run() { }
            }
            """;

        var result = RunGenerator(source, "GenTests", jobNamespace: null);

        Assert.All(result.Diagnostics, d => Assert.Equal(("ACTA0156", DiagnosticSeverity.Error), (d.Id, d.Severity)));
        Assert.Equal(
            [$"JobNamespace(\"{first}\")", $"JobNamespace(\"{second}\")"],
            result.Diagnostics.Select(d => At(d, source)).Order(StringComparer.Ordinal)
        );
        Assert.All(result.Diagnostics, d =>
            Assert.Equal(
                $"Namespaces \"{first}\" and \"{second}\" cannot share a project: their manifests would be named alike ({typeName}). Rename one of them.",
                d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            )
        );
        Assert.Empty(result.GeneratedTrees);
    }

    // Job names, input types, argument records and schedules are unique within a namespace, not across the project.
    [Fact]
    public void One_job_name_and_one_input_type_in_two_namespaces_compile_to_two_distinct_calls()
    {
        var result = RunGenerator(
            """
            using Acta;
            namespace GenTests;

            public sealed class SyncInput { public string Id { get; set; } = ""; }

            [JobNamespace("cards")]
            public static class CardJobs
            {
                [Job("sync")]
                public static void Sync(SyncInput input) { }

                [Job("refund")]
                public static void Refund(string card, decimal amount) { }
            }

            [JobNamespace("payouts")]
            public static class PayoutJobs
            {
                [Job("sync")]
                [Schedule("nightly", "0 0 * * *")]
                public static void Sync(SyncInput input) { }

                [Job("refund")]
                public static void Refund(string payout, decimal amount) { }
            }
            """,
            "GenTests",
            out var compilation,
            jobNamespace: null
        );

        Assert.Empty(result.Diagnostics);
        AssertCompilesCleanly(compilation);
        var cards = Manifest(result, "CardsJobs");
        var payouts = Manifest(result, "PayoutsJobs");
        Assert.Contains("(\"cards\", \"sync\", global::Acta.JobPayloadFormat.Json), input);", cards);
        Assert.Contains("public sealed record RefundArgs(string card, decimal amount);", cards);
        Assert.DoesNotContain("nightly", cards, StringComparison.Ordinal);
        Assert.Contains("(\"payouts\", \"sync\", global::Acta.JobPayloadFormat.Json), input);", payouts);
        Assert.Contains("public sealed record RefundArgs(string payout, decimal amount);", payouts);
        Assert.Contains("ScheduleName: \"nightly\",", payouts);
    }

    // The production path, a container that binds no namespace: the project's assembly loads, its one module initializer
    // registers both manifests, each runs its own worker, and each generated call enqueues to its own namespace.
    [Fact]
    public async Task A_process_with_two_such_manifests_runs_a_job_in_each_namespace()
    {
        var ct = TestContext.Current.CancellationToken;
        RunGenerator(
            """
            using Acta;
            namespace TwoNamespaces;

            [JobNamespace("cards")]
            public static class CardJobs
            {
                [Job("sync")]
                public static void Sync() { }
            }

            [JobNamespace("payouts")]
            public static class PayoutJobs
            {
                [Job("sync")]
                public static void Sync() { }
            }
            """,
            "TwoNamespaces",
            out var compilation,
            jobNamespace: null
        );
        using var image = new MemoryStream();
        Assert.True(compilation.Emit(image, cancellationToken: ct).Success);
        var project = Assembly.Load(image.ToArray());
        (Type Manifest, string JobNamespace)[] manifests =
        [
            (project.GetType("TwoNamespaces.CardsJobs", throwOnError: true)!, "cards"),
            (project.GetType("TwoNamespaces.PayoutsJobs", throwOnError: true)!, "payouts"),
        ];

        var dbPath = Path.Combine(Path.GetTempPath(), $"acta-class-namespaces-{Guid.NewGuid():N}.db");
        try
        {
            var host = await ActaTestHost.StartAsync(
                (j, _) =>
                {
                    j.UseSqlite(o =>
                    {
                        o.ConnectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ConnectionString;
                        o.MigrateOnStartup = true;
                    });
                    foreach (var (manifest, _) in manifests)
                    {
                        typeof(IActaBuilder).GetMethod(nameof(IActaBuilder.AddWorker))!.MakeGenericMethod(manifest).Invoke(j, [null]);
                    }
                },
                new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
                ct
            );
            try
            {
                // The module initializer, not the two AddWorker lines, is what put both in the process's registry.
                Assert.All(manifests, m => Assert.Contains(JobManifestRegistry.Loaded.Manifests, r => r.Manifest == m.Manifest));
                foreach (var (manifest, jobNamespace) in manifests)
                {
                    var job = await host.Jobs.EnqueueAsync((JobCall<NoInput>)manifest.GetMethod("Sync")!.Invoke(null, null)!, ct: ct);

                    Assert.Equal(ActaRunStatus.Completed, await host.RunOnceAsync(job, ct));
                    var ran = await host.Jobs.GetAsync(job, ct);
                    Assert.Equal((jobNamespace, "sync", JobStatusCode.Succeeded), (ran!.JobNamespace, ran.JobName, ran.Status));
                }
            }
            finally
            {
                await host.DisposeAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(dbPath);
        }
    }

    private static string Manifest(GeneratorDriverRunResult result, string typeName) =>
        Assert.Single(result.GeneratedTrees, t => t.FilePath.EndsWith($"{typeName}.g.cs", StringComparison.Ordinal)).ToString();

    private static string At(Diagnostic diagnostic, string source) =>
        source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length);
}
