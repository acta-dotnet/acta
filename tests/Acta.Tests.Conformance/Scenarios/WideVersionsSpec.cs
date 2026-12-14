using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// Every row's optimistic-concurrency version is 64-bit. Each fact plants a version past 2^32 on one row and drives a verb
/// that reads, compares or moves it, then reads the stored version back: it moved by exactly what the verb moves it, and
/// nothing on the way cut, wrapped or refused it.
/// </summary>
[ConformanceSpec(
    "versions.wide",
    "A row past a 32-bit version is read, compared and moved like any other",
    Area = "Schema",
    Contract = "A row past a 32-bit version is read, compared and moved like any other, and no verb on it cuts, wraps or refuses the value."
)]
[Deploys("add-numbers", "job-child-echo", "job-parent-one", "job-wait-signal", "recurring-ping")]
public sealed class WideVersionsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<WideVersionsSpec>>
{
    private const long Planted = 5_000_000_000;
    private const int LeaseTtlSeconds = 300;
    private const string StepName = "ship";
    private const string VariableName = "color";
    private const string TimerName = "t.nap";
    private static readonly byte Json = JobPayloadFormat.Json.Id;

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Theory(DisplayName = "A step past a 32-bit version starts, replays and completes at its version")]
    [InlineData("invoke-again")]
    [InlineData("stale")]
    [InlineData("replay")]
    [InlineData("failed")]
    [InlineData("interrupted")]
    public async Task Step(string arm)
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, fence) = await StagedAsync(ct);
        var atMostOnce = arm is "failed" or "interrupted";
        Assert.Equal(StartJobStepOutcomeCode.Invoke, (await Execution.StartJobStepAsync(fence, StepName, atMostOnce, ct)).Outcome);
        if (arm is "replay" or "failed")
        {
            var outcome = (await CompleteStepAsync(fence, succeeded: arm == "replay", 0, ct)).Outcome;
            Assert.Equal(arm == "replay" ? RecordJobStepOutcomeCode.Succeeded : RecordJobStepOutcomeCode.Failed, outcome);
        }
        await PlantAsync("steps", "job_id", fence.JobId, ct);

        var again = await Execution.StartJobStepAsync(fence, StepName, atMostOnce, ct);

        var stored = Planted;
        switch (arm)
        {
            case "invoke-again":
                Assert.Equal((StartJobStepOutcomeCode.InvokeAgain, Planted), (again.Outcome, again.Version));
                var done = await CompleteStepAsync(fence, succeeded: true, again.Version, ct);
                Assert.Equal(RecordJobStepOutcomeCode.Succeeded, done.Outcome);
                stored = Planted + 1;
                break;
            case "stale":
                var stale = await CompleteStepAsync(fence, succeeded: true, Planted - 1, ct);
                Assert.Equal(RecordJobStepOutcomeCode.StaleVersion, stale.Outcome);
                break;
            case "replay":
                Assert.Equal((StartJobStepOutcomeCode.ReplaySuccess, Planted), (again.Outcome, again.Version));
                break;
            case "failed":
                Assert.Equal((StartJobStepOutcomeCode.Failed, Planted), (again.Outcome, again.Version));
                break;
            default:
                // The at-most-once re-entry terminalizes the step one version on, and a later entry reads it there.
                Assert.Equal((StartJobStepOutcomeCode.Interrupted, Planted + 1), (again.Outcome, again.Version));
                var later = await Execution.StartJobStepAsync(fence, StepName, atMostOnce, ct);
                Assert.Equal((StartJobStepOutcomeCode.Interrupted, Planted + 1), (later.Outcome, later.Version));
                stored = Planted + 1;
                break;
        }

        Assert.Equal(stored, Assert.Single(await Db.From<StepEntity>().Where(s => s.JobId == fence.JobId).ToListAsync(ct)).Version);
    }

    [Theory(DisplayName = "A checkpoint past a 32-bit version is read, kept and moved at its version")]
    [InlineData("set")]
    [InlineData("get")]
    [InlineData("get-or-set")]
    [InlineData("variable-read")]
    [InlineData("sleep-timer")]
    [InlineData("signal-timeout")]
    [InlineData("outbox-command")]
    public async Task Checkpoint(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        var (job, fence) = await StagedAsync(ct);
        var nothingIsStale = DateTime.UtcNow.AddHours(-1);
        switch (verb)
        {
            case "sleep-timer":
                Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Suspend, (await SleepAsync(fence, ct)).Outcome);
                break;
            case "signal-timeout":
                Assert.Equal(WaitJobSignalOutcomeCode.SuspendPending, (await WaitSignalAsync(fence, ct)).Outcome);
                break;
            case "outbox-command":
                Assert.Equal(1, (await ParkAsync(job.JobId, [1, 1, 1], null, nothingIsStale, ct)).Action);
                break;
            default:
                Assert.Equal(1, (await VariableAsync(AccessJobCheckpointAction.Set, fence, "red", ct)).Found);
                break;
        }
        await PlantAsync("checkpoints", "job_id", job.JobId, ct);

        var stored = Planted;
        switch (verb)
        {
            case "set":
                Assert.Equal(1, (await VariableAsync(AccessJobCheckpointAction.Set, fence, "blue", ct)).Found);
                stored = Planted + 1;
                break;
            case "get":
                var read = await VariableAsync(AccessJobCheckpointAction.Get, fence, null, ct);
                Assert.Equal((1, Planted), (read.Found, read.Version));
                break;
            case "get-or-set":
                var kept = await VariableAsync(AccessJobCheckpointAction.GetOrSet, fence, "blue", ct);
                Assert.Equal((1, Planted), (kept.Found, kept.Version));
                Assert.Equal(Value("red"), kept.Value);
                break;
            case "variable-read":
                Assert.Equal("red", await Jobs.GetVariableOrDefaultAsync<string>(job, VariableName, ct));
                break;
            case "sleep-timer":
                await MakeDueAsync(job.JobId, ct);
                Assert.Equal(ArmOrConsumeJobSleepTimerOutcomeCode.Continue, (await SleepAsync(fence, ct)).Outcome);
                stored = Planted + 1;
                break;
            case "signal-timeout":
                await MakeDueAsync(job.JobId, ct);
                Assert.Equal(WaitJobSignalOutcomeCode.TimedOut, (await WaitSignalAsync(fence, ct)).Outcome);
                stored = Planted + 1;
                break;
            default:
                var outbox = Services.GetRequiredService<OutboxOperations>();
                var pending = await outbox.GetOutboxSignalAsync(job.JobId, OutboxSignalNames.Requeue, ct);
                Assert.Equal(Planted, pending!.Signal.Version);
                // A command parked once the pending one outlived the worker-dead window supersedes it in place.
                Assert.Equal(1, (await ParkAsync(job.JobId, [2, 2, 2], [1, 1, 1], DateTime.UtcNow.AddHours(1), ct)).Action);
                stored = Planted + 1;
                break;
        }

        Assert.Equal(stored, Assert.Single(await Db.From<CheckpointEntity>().Where(c => c.JobId == job.JobId).ToListAsync(ct)).Version);
    }

    [Fact(DisplayName = "A raise sets a signal past a 32-bit version, and the waiting job reads it on its next run")]
    public async Task Signal_raise()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-wait-signal", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(job, ct));
        await PlantAsync("checkpoints", "job_id", job.JobId, ct);

        Assert.Equal(ControlAction.Applied, (await Jobs.RaiseSignalAsync(job, "go", JobPayload.None, ct: ct)).Action);
        Assert.Equal(Planted + 1, Assert.Single(await ReadSignalsAsync(job.JobId, ct)).Version);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(job, ct));
        Assert.Equal(1, await CountVariableAsync(job.JobId, "ran.after", ct));
        Assert.Equal(Planted + 1, Assert.Single(await ReadSignalsAsync(job.JobId, ct)).Version);
    }

    [Fact(DisplayName = "A child's landing raises its parent's latch past a 32-bit version, and the parent reads the outcome")]
    public async Task Child_latch()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-one", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));
        var child = Assert.Single(await Db.From<JobEntity>().Where(j => j.ParentJobId == parent.JobId).ToListAsync(ct));
        await PlantAsync("checkpoints", "job_id", parent.JobId, ct);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(child.Id, ct));
        Assert.Equal(Planted + 1, Assert.Single(await ReadSignalsAsync(parent.JobId, ct)).Version);

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));
        Assert.Equal(42, (await Jobs.GetResultAsync<ChildEchoResult>(parent, ct)).Doubled);
    }

    [Theory(DisplayName = "An alert past a 32-bit version is delivered, raised again, acknowledged and resolved at its version")]
    [InlineData("deliver")]
    [InlineData("settle-stale")]
    [InlineData("raise-again")]
    [InlineData("acknowledge")]
    [InlineData("resolve")]
    public async Task Alert(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueAddNumbersAsync(ct);
        var key = Unique("wide-alert");
        await RaiseAlertAsync(job.JobId, key, ct);
        var alert = Assert.Single(await Db.From<AlertEntity>().Where(a => a.JobId == job.JobId).ToListAsync(ct));
        await PlantAsync("alerts", "alert_id", alert.Id, ct);
        var delivery = Services.GetRequiredService<AlertsOperations>();

        var stored = Planted + 1;
        switch (verb)
        {
            case "deliver":
                var due = await delivery.ListDeliverableAlertsAsync(
                    NamespaceId,
                    50,
                    new AlertsCursor(DateTime.MinValue, 0L, 0L),
                    after: null,
                    ct
                );
                var read = Assert.Single(due.Alerts, a => a.AlertId == alert.Id);
                Assert.Equal(Planted, read.Version);
                var settled = await delivery.UpdateAlertDeliveryAsync(
                    alert.Id,
                    read.Version,
                    AlertDeliveryStatusCode.Delivered,
                    0,
                    null,
                    ct
                );
                Assert.True(settled.Updated);
                break;
            case "settle-stale":
                var stale = await delivery.UpdateAlertDeliveryAsync(alert.Id, Planted - 1, AlertDeliveryStatusCode.Delivered, 0, null, ct);
                Assert.False(stale.Updated);
                stored = Planted;
                break;
            case "raise-again":
                await RaiseAlertAsync(job.JobId, key, ct);
                Assert.Equal(2, (await AlertRowAsync(alert.Id, ct)).OccurrenceCount);
                break;
            case "acknowledge":
                Assert.Equal(ControlAction.Applied, (await Jobs.Alerts.AcknowledgeAsync(new AlertRef(alert.AlertRef), ct: ct)).Action);
                break;
            default:
                Assert.Equal(ControlAction.Applied, (await Jobs.Alerts.ResolveAsync(new AlertRef(alert.AlertRef), ct: ct)).Action);
                break;
        }

        Assert.Equal(stored, (await AlertRowAsync(alert.Id, ct)).Version);
    }

    [Theory(DisplayName = "A definition past a 32-bit version is read, retired, overridden and redeployed at its version")]
    [InlineData("read")]
    [InlineData("retire")]
    [InlineData("retire-stale")]
    [InlineData("overrides")]
    [InlineData("overrides-stale")]
    [InlineData("register")]
    public async Task Definition(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        var definitions = Jobs.Definitions;
        if (verb == "register")
        {
            // A namespace no worker runs in, so the changed declaration reaches no running catalog.
            var catalogId = await WorkerTestOps.EnsureNamespaceAsync(Services, Unique("wide-catalog"), null, null, ct);
            var name = Unique("wide-definition");
            var registered = await DefinitionTestOps.RegisterAsync(Services, catalogId, [Declared(name, maxAttempts: 3)], ct);
            await PlantAsync("definitions", "definition_id", registered[name], ct);

            await DefinitionTestOps.RegisterAsync(Services, catalogId, [Declared(name, maxAttempts: 4)], ct);

            Assert.Equal(Planted + 1, await DefinitionVersionAsync(registered[name], ct));
            return;
        }

        var definitionId = (await definitions.GetAsync(TestNamespace, "add-numbers", ct))!.DefinitionId;
        await PlantAsync("definitions", "definition_id", definitionId, ct);
        var overrides = new DefinitionPolicyOverrides(MaxAttempts: 7);

        var stored = Planted + 1;
        switch (verb)
        {
            case "read":
                Assert.Equal(Planted, (await definitions.GetAsync(TestNamespace, "add-numbers", ct))!.Version);
                var listed = await definitions.ListAsync(new ListDefinitionsQuery(TestNamespace, PageSize: 100), ct);
                Assert.Equal(Planted, Assert.Single(listed.Items, d => d.JobName == "add-numbers").Version);
                stored = Planted;
                break;
            case "retire":
                AssertControl(
                    await definitions.RetireAsync(TestNamespace, "add-numbers", Planted, ct: ct),
                    ControlAction.Applied,
                    Planted + 1
                );
                break;
            case "retire-stale":
                var conflict = await definitions.RetireAsync(TestNamespace, "add-numbers", Planted - 1, ct: ct);
                AssertControl(conflict, ControlAction.VersionConflict, Planted);
                stored = Planted;
                break;
            case "overrides":
                var applied = await definitions.UpdateOverridesAsync(TestNamespace, "add-numbers", Planted, overrides, ct: ct);
                AssertControl(applied, ControlAction.Applied, Planted + 1);
                break;
            default:
                var refused = await definitions.UpdateOverridesAsync(TestNamespace, "add-numbers", Planted - 1, overrides, ct: ct);
                AssertControl(refused, ControlAction.VersionConflict, Planted);
                stored = Planted;
                break;
        }

        Assert.Equal(stored, await DefinitionVersionAsync(definitionId, ct));
    }

    [Theory(DisplayName = "A namespace past a 32-bit version is read, updated, suspended and resumed at its version")]
    [InlineData("read")]
    [InlineData("update")]
    [InlineData("update-stale")]
    [InlineData("suspend")]
    [InlineData("resume")]
    public async Task Namespace(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        var namespaces = Jobs.Namespaces;
        await PlantAsync("namespaces", "namespace_id", NamespaceId, ct);

        var stored = Planted + 1;
        switch (verb)
        {
            case "read":
                Assert.Equal(Planted, (await namespaces.GetAsync(TestNamespace, ct))!.Version);
                var listed = await namespaces.ListAsync(new ListNamespacesQuery(NameContains: TestNamespace, PageSize: 100), ct);
                Assert.Equal(Planted, Assert.Single(listed.Items, n => n.JobNamespace == TestNamespace).Version);
                stored = Planted;
                break;
            case "update":
                AssertControl(
                    await namespaces.UpdateAsync(TestNamespace, Planted, "other-team", null, ct: ct),
                    ControlAction.Applied,
                    Planted + 1
                );
                break;
            case "update-stale":
                var conflict = await namespaces.UpdateAsync(TestNamespace, Planted - 1, "other-team", null, ct: ct);
                AssertControl(conflict, ControlAction.VersionConflict, Planted);
                stored = Planted;
                break;
            case "suspend":
                AssertControl(await namespaces.SuspendAsync(TestNamespace, ct: ct), ControlAction.Applied, Planted + 1);
                break;
            default:
                AssertControl(await namespaces.SuspendAsync(TestNamespace, ct: ct), ControlAction.Applied, Planted + 1);
                AssertControl(await namespaces.ResumeAsync(TestNamespace, ct: ct), ControlAction.Applied, Planted + 2);
                stored = Planted + 2;
                break;
        }

        Assert.Equal(stored, (await Db.From<NamespaceEntity>().Where(n => n.Id == NamespaceId).SingleOrDefaultAsync(ct))!.Version);
    }

    [Theory(DisplayName = "A tenant past a 32-bit version is read, updated, suspended and resumed at its version")]
    [InlineData("read")]
    [InlineData("update")]
    [InlineData("update-stale")]
    [InlineData("suspend")]
    [InlineData("resume")]
    public async Task Tenant(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        var tenants = Jobs.Tenants;
        var name = Unique("wide-tenant");
        await tenants.RegisterAsync(name, ct: ct);
        var tenantId = (await tenants.GetAsync(name, ct))!.TenantId;
        await PlantAsync("tenants", "tenant_id", tenantId, ct);

        var stored = Planted + 1;
        switch (verb)
        {
            case "read":
                Assert.Equal(Planted, (await tenants.GetAsync(name, ct))!.Version);
                var listed = await tenants.ListAsync(new ListTenantsQuery(NameContains: name, PageSize: 100), ct);
                Assert.Equal(Planted, Assert.Single(listed.Items, t => t.TenantName == name).Version);
                stored = Planted;
                break;
            case "update":
                AssertControl(await tenants.UpdateAsync(name, Planted, "Other Name", null, ct: ct), ControlAction.Applied, Planted + 1);
                break;
            case "update-stale":
                AssertControl(
                    await tenants.UpdateAsync(name, Planted - 1, "Other Name", null, ct: ct),
                    ControlAction.VersionConflict,
                    Planted
                );
                stored = Planted;
                break;
            case "suspend":
                AssertControl(await tenants.SuspendAsync(name, ct: ct), ControlAction.Applied, Planted + 1);
                break;
            default:
                AssertControl(await tenants.SuspendAsync(name, ct: ct), ControlAction.Applied, Planted + 1);
                AssertControl(await tenants.ResumeAsync(name, ct: ct), ControlAction.Applied, Planted + 2);
                stored = Planted + 2;
                break;
        }

        Assert.Equal(stored, (await Db.From<TenantEntity>().Where(t => t.Id == tenantId).SingleOrDefaultAsync(ct))!.Version);
    }

    [Theory(DisplayName = "A schedule and its state past 32-bit versions are read, paused, resumed, triggered, admitted and settled")]
    [InlineData("read")]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("trigger")]
    [InlineData("admit")]
    public async Task Schedule(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        RecurringPingHandler.Reset(TestNamespace);
        var schedules = Jobs.Schedules;
        var lookup = new ScheduleLookup(TestNamespace, "recurring-ping", "every-5-minutes");
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, TestNamespace, "recurring-ping", ct);
        var scheduleId = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct)).Config.Id;
        await PlantAsync("schedules", "schedule_id", scheduleId, ct);
        await PlantAsync("schedules_state", "schedule_id", scheduleId, ct);

        var (declaration, state) = (Planted, Planted);
        switch (verb)
        {
            case "read":
                Assert.Equal(Planted, (await schedules.GetAsync(lookup, ct))!.Version);
                var listed = await schedules.ListAsync(new ListSchedulesQuery(TestNamespace, "recurring-ping"), ct);
                Assert.Equal(Planted, Assert.Single(listed.Items).Version);
                break;
            case "pause":
                AssertControl(await schedules.PauseAsync(lookup, ct: ct), ControlAction.Applied, Planted + 1);
                (declaration, state) = (Planted + 1, Planted + 1);
                break;
            case "resume":
                AssertControl(await schedules.PauseAsync(lookup, ct: ct), ControlAction.Applied, Planted + 1);
                AssertControl(await schedules.ResumeAsync(lookup, ct: ct), ControlAction.Applied, Planted + 2);
                (declaration, state) = (Planted + 2, Planted + 2);
                break;
            case "trigger":
                // A manual firing of the slot reads the declaration's version and writes neither row.
                AssertControl(await schedules.TriggerAsync(lookup, ct: ct), ControlAction.Applied, Planted);
                Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(slotId, ct)).Status);
                break;
            default:
                await Db.ExecuteRawAsync(
                    "UPDATE {schema}.schedules_state SET next_occurrence_at_utc = @p_due, next_evaluation_at_utc = @p_due "
                        + "WHERE schedule_id = @p_schedule",
                    ct,
                    ("@p_due", DateTime.UtcNow.AddSeconds(-1)),
                    ("@p_schedule", scheduleId)
                );
                // The admission compares both versions as its plan read them and moves the cursor's.
                await Runtime.AdmitOnceAsync(TestNamespace, ct);
                Assert.Equal(JobStatusCode.Ready, (await ReadJobAsync(slotId, ct)).Status);
                Assert.Equal(Planted + 1, Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct)).Cursor.Version);
                // The firing record is the slot's checkpoint, which the settlement moves.
                await PlantAsync("checkpoints", "job_id", slotId, ct);

                Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(slotId, ct));

                Assert.Equal(JobStatusCode.Idle, (await ReadJobAsync(slotId, ct)).Status);
                Assert.Single(RecurringPingHandler.TriggersFor(TestNamespace));
                var firing = Assert.Single(await Db.From<CheckpointEntity>().Where(c => c.JobId == slotId).ToListAsync(ct));
                Assert.Equal(Planted + 1, firing.Version);
                state = Planted + 1;
                break;
        }

        var row = Assert.Single(await ScheduleTestOps.ReadAsync(Db, slotId, ct));
        Assert.Equal((declaration, state), (row.Config.Version, row.Cursor.Version));
    }

    [Theory(DisplayName = "A worker past a 32-bit version heartbeats, stops, dies, is released and is stamped by a reclaim")]
    [InlineData("heartbeat")]
    [InlineData("stop")]
    [InlineData("mark-dead")]
    [InlineData("release-gone")]
    [InlineData("reclaim")]
    public async Task Worker(string verb)
    {
        var ct = TestContext.Current.CancellationToken;
        var workers = Services.GetRequiredService<WorkersOperations>();
        var workerId = await StartWorkerAsync(ct);
        await PlantAsync("workers", "worker_id", workerId, ct);

        switch (verb)
        {
            case "heartbeat":
                await workers.ExtendWorkerLeasesAsync(new ExtendWorkerLeasesCommand(workerId, LeaseTtlSeconds, false, [], []), ct);
                break;
            case "stop":
                await workers.StopWorkerAsync(NamespaceId, workerId, ct);
                Assert.Equal(WorkerStatusCode.Stopped, (await WorkerRowAsync(workerId, ct)).Status);
                break;
            case "mark-dead":
                await Db.ExecuteRawAsync(
                    "UPDATE {schema}.workers SET expires_at_utc = @p_expired WHERE worker_id = @p_id",
                    ct,
                    ("@p_expired", DateTime.UtcNow.AddHours(-2)),
                    ("@p_id", workerId)
                );
                // The sweep is global and skips rows another sweep holds, so it repeats until this worker is reaped.
                await SpecWaits.RepeatUntilAsync(
                    async () =>
                    {
                        await workers.MarkDeadWorkersAsync(3600, ct);
                        return (await WorkerRowAsync(workerId, ct)).Status;
                    },
                    status => status == WorkerStatusCode.Dead,
                    ct
                );
                break;
            case "release-gone":
                await workers.ReleaseGoneWorkersAsync([workerId], ct);
                Assert.Equal(WorkerStatusCode.Dead, (await WorkerRowAsync(workerId, ct)).Status);
                break;
            default:
                var job = await EnqueueAddNumbersAsync(ct);
                await ChaosSpecHelpers.StrandExecutingAsync(Services, NamespaceId, workerId, job.JobId, ct);
                Assert.Equal(1, (await RecoverySweep.ReclaimAtLeastOneAsync(Services, NamespaceId, ct)).Reclaimed);
                break;
        }

        Assert.Equal(Planted + 1, (await WorkerRowAsync(workerId, ct)).Version);
    }

    private static void AssertControl(IControlResponse response, ControlAction action, long version)
    {
        Assert.Equal(action, response.Action);
        Assert.Equal(version, response.Version);
    }

    private static byte[] Value(string text) => Encoding.UTF8.GetBytes($"\"{text}\"");

    private static JobDescriptor Declared(string name, int maxAttempts) =>
        new(
            JobName: name,
            HandlerType: typeof(object),
            MethodName: "M",
            InputType: typeof(int),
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

    private async Task PlantAsync(string table, string key, object id, CancellationToken ct) =>
        Assert.NotEqual(
            0,
            await Db.ExecuteRawAsync(
                $"UPDATE {{schema}}.{table} SET version = @p_version WHERE {key} = @p_id",
                ct,
                ("@p_version", Planted),
                ("@p_id", id)
            )
        );

    private Task<JobHandle> EnqueueAddNumbersAsync(CancellationToken ct) =>
        Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct);

    // A job staged Executing, as a claim leaves it, so its step and checkpoint writes pass the execution fence.
    private async Task<(EnqueueJobResponse Job, ExecutionFence Fence)> StagedAsync(CancellationToken ct)
    {
        var job = await EnqueueAddNumbersAsync(ct);
        return (job, await ExecutionFenceStaging.ExecutingAsync(Db, job.JobId, ct));
    }

    private Task<RecordJobStepResponse> CompleteStepAsync(ExecutionFence fence, bool succeeded, long version, CancellationToken ct) =>
        Execution.RecordJobStepAsync(
            succeeded
                ? new RecordJobStepCommand(fence, StepName, true, Json, Value("done"), null, version)
                : new RecordJobStepCommand(fence, StepName, false, 0, null, "carrier offline", version),
            ct
        );

    private Task<AccessJobCheckpointResponse> VariableAsync(
        AccessJobCheckpointAction action,
        ExecutionFence fence,
        string? value,
        CancellationToken ct
    ) =>
        Execution.AccessJobCheckpointAsync(
            new AccessJobCheckpointCommand(
                action,
                fence,
                CheckpointKindCode.Variable,
                VariableName,
                value is null ? (byte)0 : Json,
                value is null ? null : Value(value)
            ),
            ct
        );

    private Task<ArmOrConsumeJobSleepTimerResponse> SleepAsync(ExecutionFence fence, CancellationToken ct) =>
        Execution.ArmOrConsumeJobSleepTimerAsync(new ArmOrConsumeJobSleepTimerCommand(fence, TimerName, 600, null), ct);

    private Task<WaitJobSignalResponse> WaitSignalAsync(ExecutionFence fence, CancellationToken ct) =>
        Services.GetRequiredService<SignalsOperations>().WaitJobSignalAsync(fence, CheckpointKindCode.Signal, "go", 600, null, ct);

    private Task<ParkOutboxSignalResponse> ParkAsync(
        long jobId,
        byte[] value,
        byte[]? replaceable,
        DateTime staleBefore,
        CancellationToken ct
    ) =>
        Services
            .GetRequiredService<ParkOutboxSignalHandler>()
            .HandleAsync(new ParkOutboxSignalCommand(jobId, OutboxSignalNames.Requeue, 1, value, staleBefore, replaceable), ct);

    private async Task MakeDueAsync(long jobId, CancellationToken ct) =>
        Assert.Equal(
            1,
            await Db.ExecuteRawAsync(
                "UPDATE {schema}.checkpoints SET due_at_utc = @p_due WHERE job_id = @p_id",
                ct,
                ("@p_due", DateTime.UtcNow.AddMinutes(-5)),
                ("@p_id", jobId)
            )
        );

    private Task<RaiseAlertResponse> RaiseAlertAsync(long jobId, string key, CancellationToken ct) =>
        AlertTestOps.RaiseAsync(
            Services,
            TestNamespace,
            jobId,
            AlertSeverityCode.Error,
            AlertKindCode.Manual,
            "wide alert",
            "an alert past a 32-bit version",
            "ops",
            AlertDeliveryStatusCode.Pending,
            key,
            ct
        );

    private async Task<AlertEntity> AlertRowAsync(long alertId, CancellationToken ct) =>
        Assert.Single(await Db.From<AlertEntity>().Where(a => a.Id == alertId).ToListAsync(ct));

    private async Task<long> DefinitionVersionAsync(int definitionId, CancellationToken ct) =>
        (await Db.From<DefinitionEntity>().Where(d => d.Id == definitionId).SingleOrDefaultAsync(ct))!.Version;

    private async Task<WorkerEntity> WorkerRowAsync(int workerId, CancellationToken ct) =>
        (await Db.From<WorkerEntity>().Where(w => w.Id == workerId).SingleOrDefaultAsync(ct))!;

    private async Task<int> StartWorkerAsync(CancellationToken ct) =>
        (
            await WorkerTestOps.StartAsync(
                Services,
                TestNamespace,
                ownerTeam: null,
                description: null,
                hostName: Unique("wide-host"),
                deploymentVersion: "test",
                engineVersion: null,
                dotnetVersion: null,
                processId: 0,
                maxConcurrentExecutors: 1,
                ct
            )
        ).WorkerId;
}
