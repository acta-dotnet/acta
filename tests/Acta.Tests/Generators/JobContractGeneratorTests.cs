using System.Text.Json;
using System.Text.Json.Serialization;
using Acta.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// <see cref="JobContractGenerator"/> source generation, diagnostics, incremental caching, and runtime routing/AOT
/// checks for <see cref="JobContractAttribute"/>.
/// </summary>
public sealed partial class JobContractGeneratorTests
{
    private sealed record ContractOrder(string OrderId);

    private sealed record ContractReceipt(string ReceiptId);

    private sealed record UnregisteredContractPayload(string Value);

    private static (GeneratorDriverRunResult Result, Compilation Output) Run(string source, string? rootNamespace = "Shop.Contracts")
    {
        var referencePaths = new HashSet<string>(
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator),
            StringComparer.OrdinalIgnoreCase
        )
        {
            typeof(JobContractAttribute).Assembly.Location,
        };

        var compilation = CSharpCompilation.Create(
            "Shop.Contracts",
            [CSharpSyntaxTree.ParseText(source, path: "Contracts.cs")],
            referencePaths.Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithSpecificDiagnosticOptions(
                new Dictionary<string, ReportDiagnostic> { ["CS1701"] = ReportDiagnostic.Suppress, ["CS1702"] = ReportDiagnostic.Suppress }
            )
        );

        var options = new TestConfigOptionsProvider(rootNamespace, enableAotAnalyzer: null);
        var result = CSharpGeneratorDriver
            .Create(generators: [new JobContractGenerator().AsSourceGenerator()], optionsProvider: options)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _)
            .GetRunResult();

        return (result, output);
    }

    [Fact]
    public void Emits_module_initializer_for_valid_JobContract_types_and_caches_incrementally()
    {
        const string source = """
            using Acta;
            namespace Shop.Contracts;

            [JobContract("welcome-emails", "send-welcome-email")]
            public sealed record SendWelcomeEmail(string UserId, string Email);

            [JobContract("billing", "charge-order", ResultType = typeof(ChargeReceipt))]
            public sealed record ChargeOrder(string OrderId);

            public sealed record ChargeReceipt(string TransactionId);
            """;

        var (result, output) = Run(source);

        Assert.Empty(result.Diagnostics);
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = Assert.Single(result.Results.Single().GeneratedSources);
        Assert.Equal("ActaJobContracts.g.cs", generated.HintName);
        var text = generated.SourceText.ToString();
        Assert.Contains("ModuleInitializer", text, StringComparison.Ordinal);
        Assert.Contains(
            "RegisterContract(typeof(global::Shop.Contracts.SendWelcomeEmail), \"welcome-emails\", \"send-welcome-email\", global::Acta.JobPayloadFormat.Json);",
            text,
            StringComparison.Ordinal
        );
        Assert.Contains(
            "RegisterContract(typeof(global::Shop.Contracts.ChargeOrder), \"billing\", \"charge-order\", global::Acta.JobPayloadFormat.Json, typeof(global::Shop.Contracts.ChargeReceipt), global::Acta.JobPayloadFormat.Json);",
            text,
            StringComparison.Ordinal
        );

        GeneratorRerun.AssertNoOutputReruns(new JobContractGenerator(), output);
    }

    [Fact]
    public void Invalid_JobContract_declarations_report_compile_time_diagnostics()
    {
        const string source = """
            using Acta;
            namespace Shop.Contracts;

            [JobContract("Bad Namespace", "Bad_Job", Format = "unknown-fmt")]
            public sealed record BrokenInput(string Id);

            [JobContract("shop", "generic-job")]
            public sealed record GenericInput<T>(T Value);

            [JobContract("shop", "orphan-result-format", ResultFormat = "json")]
            public sealed record OrphanResultFormat(string Id);
            """;

        var (result, _) = Run(source);
        var ids = result.Diagnostics.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("ACTA0153", ids);
        Assert.Contains("ACTA0102", ids);
        Assert.Contains("ACTA0132", ids);
        Assert.Contains("ACTA0103", ids);
    }

    [Fact]
    public void Registered_contract_routes_enqueues_checks_types_and_validates_aot_metadata()
    {
        JobManifestRegistry.RegisterContract(
            typeof(ContractOrder),
            "contracts-ns",
            "submit-order",
            JobPayloadFormat.Json,
            typeof(ContractReceipt),
            JobPayloadFormat.Json
        );

        var serializers = new JobPayloadSerializerRegistry([JsonJobPayloadSerializer.Default]);
        var routing = new JobRequestRouting(serializers);
        var request = routing.FromInput(new ContractOrder("ord-7"), options: null);

        Assert.Equal("contracts-ns", request.JobNamespace);
        Assert.Equal("submit-order", request.JobName);
        Assert.Equal(JobPayloadFormat.Json, request.Input.Format);

        // Result type check enforces declared contract ResultType.
        routing.EnsureResultType<ContractReceipt>("contracts-ns", "submit-order");
        Assert.Throws<InvalidOperationException>(() => routing.EnsureResultType<string>("contracts-ns", "submit-order"));

        // AOT metadata validation checks contract input and result types too.
        var emptyAot = new JobPayloadSerializerRegistry([
            new JsonJobPayloadSerializer(new JsonSerializerOptions { TypeInfoResolver = EmptyJsonContext.Default }),
        ]);
        var refusal = JsonMetadataValidator.Refusal(
            [],
            [
                new JobManifestRegistry.JobContractEntry(
                    typeof(UnregisteredContractPayload),
                    "contracts-ns",
                    "aot-check",
                    JobPayloadFormat.Json,
                    typeof(ContractReceipt),
                    JobPayloadFormat.Json
                ),
            ],
            emptyAot
        );
        Assert.NotNull(refusal);
        Assert.Contains("UnregisteredContractPayload", refusal, StringComparison.Ordinal);
        Assert.Contains("ContractReceipt", refusal, StringComparison.Ordinal);
    }

    [JsonSerializable(typeof(int))]
    private sealed partial class EmptyJsonContext : JsonSerializerContext;
}
