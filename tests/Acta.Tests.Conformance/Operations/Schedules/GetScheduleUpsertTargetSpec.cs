using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Schedules;

/// <summary>
/// Conformance for <c>GetScheduleUpsertTarget</c>, the transactional lookup that takes the namespace's exclusive
/// schedule lock and reads the definition, existing schedule, and optional tenant before upserting a dynamic schedule.
/// </summary>
[ConformanceSpec(
    "get-schedule-upsert-target.lookup",
    "GetScheduleUpsertTarget resolves target state under the lock",
    Area = "Scheduling",
    Contract = "GetScheduleUpsertTarget returns null for a missing namespace and resolves definition, schedule, tenant, and clock otherwise."
)]
public sealed class GetScheduleUpsertTargetSpec : ActaStorageTestBase<ConformanceFixture>
{
    private GetScheduleUpsertTargetHandler TargetHandler => Services.GetRequiredService<GetScheduleUpsertTargetHandler>();

    private Task<GetScheduleUpsertTargetResponse?> ReadTargetAsync(
        string jobNamespace,
        string jobName,
        string scheduleName,
        string? tenantName,
        CancellationToken ct
    ) =>
        Db.RunInTransactionAsync(
            (tx, token) =>
                TargetHandler.HandleAsync(new GetScheduleUpsertTargetQuery(jobNamespace, jobName, scheduleName, tenantName, tx), token),
            commit: static _ => false,
            ct
        );

    [Fact(DisplayName = "Missing namespace returns null; existing definition, schedule, and tenant resolve cleanly")]
    public async Task Resolves_missing_and_existing_targets()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await ReadTargetAsync(Unique("no-ns"), "no-job", "s1", null, ct));

        var jobName = Unique("target");
        var missingDef = await ReadTargetAsync(TestNamespace, jobName, "s1", null, ct);
        Assert.NotNull(missingDef);
        Assert.Equal(TestNamespaceId, missingDef.NamespaceId);
        Assert.Null(missingDef.DefinitionId);

        var defId = (await DefinitionTestOps.RegisterAsync(Services, TestNamespaceId, [Def(jobName)], ct))[jobName];
        var tenantName = Unique("acme");
        await Services.GetRequiredService<IJobs>().Tenants.RegisterAsync(tenantName, ct: ct);

        var before = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);
        var fresh = await ReadTargetAsync(TestNamespace, jobName, "s1", tenantName, ct);
        var after = await Services.GetRequiredService<IActaClock>().GetUtcNowAsync(ct);

        Assert.NotNull(fresh);
        Assert.Equal(defId, fresh.DefinitionId);
        Assert.Equal(DefinitionStatusCode.Active, fresh.DefinitionStatus);
        Assert.Equal(ScheduledDeliveryCode.PerOccurrence, fresh.ScheduledDelivery);
        Assert.Null(fresh.ScheduleId);
        Assert.Equal(TenantStatusCode.Active, fresh.TenantStatus);
        Assert.InRange(DateTime.SpecifyKind(fresh.NowUtc, DateTimeKind.Utc), before.AddSeconds(-2), after.AddSeconds(2));

        var created = await Services
            .GetRequiredService<IJobs>()
            .Schedules.UpsertAsync(
                new ScheduleLookup(TestNamespace, jobName, "s1"),
                new UpsertScheduleRequest(Expression: "*/5 * * * *", TenantName: tenantName),
                ct
            );
        Assert.Equal(ControlAction.Applied, created.Action);

        var existing = await ReadTargetAsync(TestNamespace, jobName, "s1", tenantName, ct);
        Assert.NotNull(existing);
        Assert.NotNull(existing.ScheduleId);
        Assert.Equal(ScheduleOriginCode.Dynamic, existing.ScheduleOrigin);
        Assert.Equal(ScheduleStatusCode.Active, existing.ScheduleStatus);
    }

    private static JobDescriptor Def(string name) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(void),
            ResultType: null,
            InputPayloadFormat: JobPayloadFormat.None,
            ResultPayloadFormat: null,
            Priority: JobPriorityCode.Normal,
            MaxAttempts: 1,
            EventRecording: EventRecordingCode.Audit,
            AlertProfile: AlertProfileCode.None,
            FiringFailurePolicy: FiringFailurePolicyCode.Continue,
            ScheduledDelivery: ScheduledDeliveryCode.PerOccurrence,
            Invoker: null!,
            DeserializeInput: null!,
            SerializeResult: null
        );
}
