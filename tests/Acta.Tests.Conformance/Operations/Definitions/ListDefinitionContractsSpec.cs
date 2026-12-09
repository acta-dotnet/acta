using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Definitions;

/// <summary>Conformance for the catalog read a worker makes at startup and on the policy reload: every definition of one namespace, retired ones included, with its effective policy.</summary>
[ConformanceSpec(
    "list-definition-contracts.catalog",
    "The catalog read returns every definition of one namespace",
    Area = "Catalog",
    Contract = "ListDefinitionContracts returns every definition of one namespace, retired ones included, with its contract, hash, status, and override-aware effective policy."
)]
public sealed class ListDefinitionContractsSpec : ActaStorageTestBase<ConformanceFixture>
{
    private async Task<IReadOnlyList<StoredDefinitionContract>> ReadAsync(int namespaceId, CancellationToken ct) =>
        (
            await Services
                .GetRequiredService<ListDefinitionContractsHandler>()
                .HandleAsync(new ListDefinitionContractsQuery(namespaceId), ct)
        ).Contracts;

    private async Task<int> RegisterAsync(int namespaceId, string name, int maxAttempts, CancellationToken ct) =>
        (await DefinitionTestOps.RegisterAsync(Services, namespaceId, [Def(name, maxAttempts)], ct))[name];

    private async Task<long> VersionAsync(int definitionId, CancellationToken ct) =>
        (await Db.From<DefinitionEntity>().Where(d => d.Id == definitionId).SingleOrDefaultAsync(ct))!.Version;

    [Fact(DisplayName = "A namespace without definitions reads an empty catalog")]
    public async Task Empty_namespace_reads_empty()
    {
        var ct = TestContext.Current.CancellationToken;

        Assert.Empty(await ReadAsync(TestNamespaceId, ct));
    }

    [Fact(DisplayName = "Each definition reads back its identity, contract, hash, status, and policy")]
    public async Task Definition_reads_back_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = Unique("contract-a");
        var second = Unique("contract-b");
        var firstId = await RegisterAsync(TestNamespaceId, first, 3, ct);
        var secondId = await RegisterAsync(TestNamespaceId, second, 5, ct);

        var catalog = (await ReadAsync(TestNamespaceId, ct)).ToDictionary(c => c.DefinitionName);

        Assert.Equal([first, second], catalog.Keys.Order(StringComparer.Ordinal));
        var stored = catalog[first];
        Assert.Equal(firstId, stored.DefinitionId);
        Assert.Equal(typeof(int).FullName, stored.Contract.InputTypeName);
        Assert.Equal(JobPayloadFormat.Json.Id, stored.Contract.InputFormatId);
        Assert.False(string.IsNullOrEmpty(stored.DefinitionHash));
        Assert.Equal(DefinitionStatusCode.Active, stored.Status);
        Assert.Equal(3, stored.Effective.MaxAttempts);
        Assert.Equal(secondId, catalog[second].DefinitionId);
        Assert.Equal(5, catalog[second].Effective.MaxAttempts);
    }

    /// <summary>A contract type whose own name holds letters outside ASCII.</summary>
    public sealed record Naročilo注文(int Id);

    [Fact(DisplayName = "A contract type named in any script reads back with its name whole")]
    public async Task A_type_name_in_any_script_reads_back_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("contract-script");
        var type = typeof(Naročilo注文);
        var descriptor = Def(name, 3, type) with { ResultType = type, ResultPayloadFormat = JobPayloadFormat.Json };
        await DefinitionTestOps.RegisterAsync(Services, TestNamespaceId, [descriptor], ct);

        var stored = Assert.Single(await ReadAsync(TestNamespaceId, ct), c => c.DefinitionName == name);

        Assert.Contains("Naro\u010dilo\u6ce8\u6587", type.FullName, StringComparison.Ordinal);
        Assert.Equal((type.FullName, type.FullName), (stored.Contract.InputTypeName, stored.Contract.ResultTypeName));
    }

    [Fact(DisplayName = "An operator override reads back as the effective policy")]
    public async Task Override_is_the_effective_policy()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("contract-ovr");
        var id = await RegisterAsync(TestNamespaceId, name, 3, ct);

        await DefinitionTestOps.UpdateOverridesAsync(
            Services,
            TestNamespace,
            name,
            await VersionAsync(id, ct),
            new DefinitionPolicyOverrides(MaxAttempts: 9),
            "tester",
            null,
            ct
        );

        Assert.Equal(9, Assert.Single(await ReadAsync(TestNamespaceId, ct)).Effective.MaxAttempts);
    }

    [Fact(DisplayName = "A retired definition stays in the catalog with its Retired status")]
    public async Task Retired_definition_is_listed()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("contract-retired");
        var id = await RegisterAsync(TestNamespaceId, name, 3, ct);

        var retired = await Services
            .GetRequiredService<IJobs>()
            .As("tester")
            .Definitions.RetireAsync(TestNamespace, name, await VersionAsync(id, ct), "left the build", ct);
        Assert.Equal(ControlAction.Applied, retired.Action);

        Assert.Equal(DefinitionStatusCode.Retired, Assert.Single(await ReadAsync(TestNamespaceId, ct)).Status);
    }

    [Fact(DisplayName = "The catalog holds only the asked namespace's definitions")]
    public async Task Catalog_is_scoped_to_its_namespace()
    {
        var ct = TestContext.Current.CancellationToken;
        var otherNamespaceId = await Seeder.SeedJobNamespaceAsync(Unique("contracts-other"), ct: ct);
        var mine = Unique("contract-mine");
        await RegisterAsync(TestNamespaceId, mine, 3, ct);
        await RegisterAsync(otherNamespaceId, Unique("contract-theirs"), 3, ct);

        Assert.Equal(mine, Assert.Single(await ReadAsync(TestNamespaceId, ct)).DefinitionName);
    }

    private static JobDescriptor Def(string name, int maxAttempts, Type? inputType = null) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: inputType ?? typeof(int),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.Json,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Bulk,
            MaxAttempts: maxAttempts,
            EventRecording: EventRecordingCode.Failures,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.Permanent,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        );
}
