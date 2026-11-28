using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>
/// Conformance for the subject an event names: beside its kind and internal id, the list read answers the subject's public
/// identity, read from the subject's own row, and null once that row is gone.
/// </summary>
[ConformanceSpec(
    "list-job-events.subject",
    "An event names its subject by the subject's public identity",
    Area = "Reads",
    Contract = "An event lists its subject by its public identity: a job's, worker's or alert's ref, another subject's name or namespace path, and null once its row is gone."
)]
[Deploys("add-numbers")]
public sealed class ListEventsSubjectSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListEventsSubjectSpec>>
{
    private async Task<ListEventsItem> SingleEventAsync(ListEventsQuery query, EntityCode entity, CancellationToken ct)
    {
        var listed = Assert.Single((await Operations.Ledger.ListEventsAsync(query, ct)).Items);
        Assert.Equal(entity, listed.Entity);
        return listed;
    }

    private Task<EnqueueJobResponse> EnqueueAsync(CancellationToken ct) =>
        Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2))), ct);

    [Fact(DisplayName = "A job event's subject is the job's ref")]
    public async Task A_job_events_subject_is_its_ref()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(enqueued, "operator stop", ct: ct)).Action);

        var listed = await SingleEventAsync(
            new ListEventsQuery(Job: enqueued.JobRef, EventCode: EventCode.JobCancelled),
            EntityCode.Job,
            ct
        );

        Assert.Equal(enqueued.JobRef.ToString(), listed.Subject);
    }

    [Fact(DisplayName = "A worker event's subject is the worker's ref")]
    public async Task A_worker_events_subject_is_its_ref()
    {
        var ct = TestContext.Current.CancellationToken;
        var workerRef = WorkerRef.New();
        await WorkerTestOps.StartAsync(
            Services,
            TestNamespace,
            "test",
            null,
            "subject-host",
            "v1",
            null,
            null,
            4244,
            4,
            ct,
            workerRef.Value
        );

        var listed = await SingleEventAsync(
            new ListEventsQuery(Worker: workerRef, EventCode: EventCode.WorkerStarted),
            EntityCode.Worker,
            ct
        );

        Assert.Equal(workerRef.ToString(), listed.Subject);
    }

    [Fact(DisplayName = "An alert event's subject is the alert's ref")]
    public async Task An_alert_events_subject_is_its_ref()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(ct);
        var raised = await AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            enqueued.JobId,
            AlertSeverityCode.Info,
            AlertKindCode.Manual,
            "subject alert",
            "subject message",
            "default",
            AlertDeliveryStatusCode.Pending,
            null,
            ct
        );
        var alertRef = new AlertRef(raised.AlertRef);
        Assert.Equal(ControlAction.Applied, (await Operations.Alerts.AcknowledgeAsync(alertRef, "seen", "op-1", ct)).Action);

        var listed = await SingleEventAsync(
            new ListEventsQuery(LineageRoot: enqueued.JobRef, EventCode: EventCode.AlertAcknowledged),
            EntityCode.Alert,
            ct
        );

        Assert.Equal(alertRef.ToString(), listed.Subject);
    }

    [Fact(DisplayName = "A calendar event's subject is the calendar's path under its namespace")]
    public async Task A_calendar_events_subject_is_its_path()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("subject-hours");
        var saved = await Operations.Calendars.SaveDraftAsync(
            new CalendarLookup(TestNamespace, name),
            CalendarRoleCode.Availability,
            CalendarTestOps.AvailabilityDefinition,
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, saved.Action);

        var listed = await SingleEventAsync(
            new ListEventsQuery(JobNamespace: TestNamespace, EventCode: EventCode.CalendarDraftSaved),
            EntityCode.Calendar,
            ct
        );

        Assert.Equal($"{TestNamespace}/{name}", listed.Subject);
    }

    [Fact(DisplayName = "A definition event's subject is the definition's path under its namespace")]
    public async Task A_definition_events_subject_is_its_path()
    {
        var ct = TestContext.Current.CancellationToken;
        var definition = await Operations.Definitions.GetAsync(TestNamespace, "add-numbers", ct);
        var updated = await DefinitionTestOps.UpdateOverridesAsync(
            Services,
            TestNamespace,
            "add-numbers",
            definition!.Version,
            new DefinitionPolicyOverrides(MaxAttempts: 3),
            "op-1",
            null,
            ct
        );
        Assert.Equal(ControlAction.Applied, updated.Action);

        var listed = await SingleEventAsync(
            new ListEventsQuery(JobNamespace: TestNamespace, EventCode: EventCode.DefinitionOverridesUpdated),
            EntityCode.Definition,
            ct
        );

        Assert.Equal($"{TestNamespace}/add-numbers", listed.Subject);
    }

    [Fact(DisplayName = "A namespace event's subject is the namespace's name")]
    public async Task A_namespace_events_subject_is_its_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var version = (await Operations.Namespaces.GetAsync(TestNamespace, ct))!.Version;
        Assert.Equal(
            ControlAction.Applied,
            (await Operations.Namespaces.UpdateAsync(TestNamespace, version, "team-a", null, null, "op-1", ct)).Action
        );

        var listed = await SingleEventAsync(
            new ListEventsQuery(JobNamespace: TestNamespace, EventCode: EventCode.NamespaceUpdated),
            EntityCode.Namespace,
            ct
        );

        Assert.Equal(TestNamespace, listed.Subject);
    }

    [Fact(DisplayName = "A tenant event's subject is the tenant's name")]
    public async Task A_tenant_events_subject_is_its_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var tenantName = Unique("subject-tenant");
        var tenantId = (await Operations.Tenants.RegisterAsync(tenantName, null, null, ct)).TenantId;
        Assert.Equal(ControlAction.Applied, (await Operations.Tenants.SuspendAsync(tenantName, "hold", "op-1", ct)).Action);

        var listed = await SingleEventAsync(
            new ListEventsQuery(Entity: EntityCode.Tenant, EntityId: tenantId, EventCode: EventCode.TenantSuspended),
            EntityCode.Tenant,
            ct
        );

        Assert.Equal(tenantName, listed.Subject);
    }

    [Fact(DisplayName = "An event of a job retention deleted lists with no subject")]
    public async Task An_event_of_a_deleted_job_has_no_subject()
    {
        var ct = TestContext.Current.CancellationToken;
        var enqueued = await EnqueueAsync(ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.CancelAsync(enqueued, "operator stop", ct: ct)).Action);
        await RetentionTestOps.ExpireJobAsync(Services, Runtime.RegisteredNamespaceIds[TestNamespace], enqueued.JobId, ct);

        var listed = await SingleEventAsync(
            new ListEventsQuery(Entity: EntityCode.Job, EntityId: enqueued.JobId, EventCode: EventCode.JobCancelled),
            EntityCode.Job,
            ct
        );

        Assert.Null(listed.Subject);
        Assert.Null(listed.JobRef);
    }
}
