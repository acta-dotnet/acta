using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Definitions;

/// <summary>Conformance for the durable-name manifest a registration stores with each definition.</summary>
[ConformanceSpec(
    "register-definitions.manifest",
    "A definition stores the durable names its build read",
    Area = "Catalog",
    Contract = "Stores the descriptor's durable-name manifest as given, or every kind unknown, and hashes it, so changed names change the definition."
)]
public sealed class RegisterDefinitionsManifestSpec : ActaStorageTestBase<ConformanceFixture>
{
    // As the generator writes them: a pattern hole, and a non-ASCII character escaped to keep the text ASCII.
    private const string Charge =
        """{"manifest":1,"names":[{"guard":"at-most-once","kind":"step","name":"charge-{}"},{"kind":"signal","name":"café"}],"unknown":["variable"]}""";

    private const string Renamed =
        """{"manifest":1,"names":[{"guard":"at-most-once","kind":"step","name":"charge-card-{}"},{"kind":"signal","name":"café"}],"unknown":["variable"]}""";

    private static JobDescriptor Def(string name, string? manifest) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(int),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Bulk,
            MaxAttempts: 3,
            EventRecording: EventRecordingCode.Failures,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        )
        {
            DurableNames = manifest,
        };

    private Task<RegisterDefinitionsResponse> RegisterAsync(string name, string? manifest, CancellationToken ct) =>
        DefinitionTestOps.RegisterDefinitionsAsync(Services, TestNamespaceId, [Def(name, manifest)], ct);

    private async Task<DefinitionEntity> ReadAsync(string name, CancellationToken ct) =>
        (
            await Db.From<DefinitionEntity>()
                .Where(d => d.NamespaceId == TestNamespaceId && d.DefinitionName == name)
                .SingleOrDefaultAsync(ct)
        )!;

    [Fact(DisplayName = "A definition stores its descriptor's manifest as the descriptor carries it")]
    public async Task A_definition_stores_the_descriptors_manifest()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("manifest-stored");

        await RegisterAsync(name, Charge, ct);

        Assert.Equal(Charge, (await ReadAsync(name, ct)).Manifest);
    }

    [Fact(DisplayName = "A descriptor without a manifest stores every kind unknown")]
    public async Task A_descriptor_without_a_manifest_stores_every_kind_unknown()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("manifest-none");

        await RegisterAsync(name, null, ct);

        Assert.Equal(
            """{"manifest":1,"names":[],"unknown":["child","signal","step","timer","variable"]}""",
            (await ReadAsync(name, ct)).Manifest
        );
    }

    [Fact(DisplayName = "The same names registered again write no definition")]
    public async Task The_same_names_registered_again_write_no_definition()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("manifest-same");
        await RegisterAsync(name, Charge, ct);
        var before = await ReadAsync(name, ct);

        var again = await RegisterAsync(name, Charge, ct);

        Assert.Empty(again.Changed);
        var after = await ReadAsync(name, ct);
        Assert.Equal((before.Version, before.ModifiedAtUtc), (after.Version, after.ModifiedAtUtc));
    }

    [Fact(DisplayName = "A renamed step changes the definition, its version, and its stored manifest")]
    public async Task A_renamed_step_changes_the_definition()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("manifest-renamed");
        await RegisterAsync(name, Charge, ct);
        var before = await ReadAsync(name, ct);

        var renamed = await RegisterAsync(name, Renamed, ct);

        Assert.Equal([name], renamed.Changed);
        var after = await ReadAsync(name, ct);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Equal(Renamed, after.Manifest);
    }
}
