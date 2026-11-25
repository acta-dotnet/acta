using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Definitions;

/// <summary>Conformance for the manifest read a deploy compares a build's durable names with.</summary>
[ConformanceSpec(
    "list-definition-manifests.named",
    "The manifest read answers the named definitions of one namespace",
    Area = "Catalog",
    Contract = "ListDefinitionManifests answers the stored manifest of each named definition in one namespace, and nothing for a name with no definition there."
)]
public sealed class ListDefinitionManifestsSpec : ActaStorageTestBase<ConformanceFixture>
{
    private static JobDescriptor Def(string name, string manifest) =>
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

    private static string Manifest(string step) => $$"""{"manifest":1,"names":[{"kind":"step","name":"{{step}}"}],"unknown":[]}""";

    [Fact(DisplayName = "The read answers each named definition's manifest and nothing for a name with no definition")]
    public async Task The_read_answers_the_named_definitions()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = Unique("manifests-a");
        var second = Unique("manifests-b");
        var unnamed = Unique("manifests-c");
        await DefinitionTestOps.RegisterAsync(
            Services,
            TestNamespaceId,
            [Def(first, Manifest("load")), Def(second, Manifest("send")), Def(unnamed, Manifest("skip"))],
            ct
        );

        var read = await Services
            .GetRequiredService<ListDefinitionManifestsHandler>()
            .HandleAsync(new ListDefinitionManifestsQuery(TestNamespaceId, [first, second, Unique("manifests-absent")]), ct);

        Assert.Equal(
            [(first, Manifest("load")), (second, Manifest("send"))],
            read.Manifests.Select(m => (m.Key, m.Value)).OrderBy(m => m.Key, StringComparer.Ordinal)
        );
    }
}
