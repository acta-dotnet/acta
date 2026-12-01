using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Definitions;

/// <summary>Conformance for the input template a registration stores with each definition.</summary>
[ConformanceSpec(
    "register-definitions.input-template",
    "A definition stores the input template its build carries",
    Area = "Catalog",
    Contract = "Stores the descriptor's input template as given, or none, and hashes it, so a changed template rewrites the definition."
)]
public sealed class RegisterDefinitionsInputTemplateSpec : ActaStorageTestBase<ConformanceFixture>
{
    // A template as the generator writes it: compact, with a non-ASCII member name kept as it is.
    private const string Invoice = """{"invoiceId":0,"café":null}""";

    private const string Renamed = """{"invoiceRef":"","café":null}""";

    private static JobDescriptor Def(string name, string? template) =>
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
            InputTemplateJson = template,
        };

    private Task<RegisterDefinitionsResponse> RegisterAsync(string name, string? template, CancellationToken ct) =>
        DefinitionTestOps.RegisterDefinitionsAsync(Services, TestNamespaceId, [Def(name, template)], ct);

    private async Task<DefinitionEntity> ReadAsync(string name, CancellationToken ct) =>
        (
            await Db.From<DefinitionEntity>()
                .Where(d => d.NamespaceId == TestNamespaceId && d.DefinitionName == name)
                .SingleOrDefaultAsync(ct)
        )!;

    [Fact(DisplayName = "A definition stores its descriptor's input template as the descriptor carries it")]
    public async Task A_definition_stores_the_descriptors_template()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("template-stored");

        await RegisterAsync(name, Invoice, ct);

        Assert.Equal(Invoice, (await ReadAsync(name, ct)).InputTemplateJson);
    }

    [Fact(DisplayName = "A descriptor without a template stores none")]
    public async Task A_descriptor_without_a_template_stores_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("template-none");

        await RegisterAsync(name, null, ct);

        Assert.Null((await ReadAsync(name, ct)).InputTemplateJson);
    }

    [Fact(DisplayName = "A changed template changes the definition, its version, and its stored template")]
    public async Task A_changed_template_changes_the_definition()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("template-changed");
        await RegisterAsync(name, Invoice, ct);
        var before = await ReadAsync(name, ct);

        var changed = await RegisterAsync(name, Renamed, ct);

        Assert.Equal([name], changed.Changed);
        var after = await ReadAsync(name, ct);
        Assert.Equal((before.Version + 1, Renamed), (after.Version, after.InputTemplateJson));
        Assert.NotEqual(before.DefinitionHash, after.DefinitionHash);
    }
}
