using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Engine.Catalog;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>
/// A ref addressed to another ledger is refused before its identity is used, on every lookup that takes one; a bare ref
/// and one addressed to this ledger's ref, name or an alias pass.
/// </summary>
[ConformanceSpec(
    "ledger-address.refused",
    "A ref addressed to another ledger is refused before it is used",
    Area = "Reads",
    Contract = "A ref addressed, by name or by ref, to a ledger this one is not throws LedgerMismatchException before any of a call's refs is used, after one read of the row."
)]
public sealed class LedgerAddressSpec : LedgerSpecBase
{
    [Fact(
        DisplayName = "A job lookup with this ledger's address finds the job, and one with another ledger's throws by ref, by id, and in a wait"
    )]
    public async Task A_job_lookup_with_another_ledgers_address_throws()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueOnLedgerAsync("eu", ct);
        var jobs = Services.GetRequiredService<IJobs>();
        var foreign = new JobRef(job.JobRef.Value, "zz");

        Assert.Equal(job.JobId, (await jobs.GetAsync(new JobRef(job.JobRef.Value, "eu"), ct))?.JobId);
        var thrown = await Assert.ThrowsAsync<LedgerMismatchException>(() => jobs.GetAsync(foreign, ct));
        Assert.Contains($"{foreign.Bare} is addressed to ledger 'zz'", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("@", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("'eu'", thrown.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<LedgerMismatchException>(() =>
            jobs.GetAsync(new EnqueueJobResponse(job.JobId, foreign, EnqueueJobAction.Inserted), ct)
        );
        await Assert.ThrowsAsync<LedgerMismatchException>(() =>
            jobs.WaitAsync(new EnqueueJobResponse(job.JobId, foreign, EnqueueJobAction.Inserted), TimeSpan.FromSeconds(30), ct)
        );
        await Assert.ThrowsAsync<LedgerMismatchException>(() => jobs.CancelAsync(foreign, ct: ct));
        // A name no checkpoint can be stored under is refused by the address too, before the name is judged.
        await Assert.ThrowsAsync<LedgerMismatchException>(() =>
            jobs.GetCheckpointValueAsync(foreign, CheckpointKindCode.Variable, "Not Storable", ct)
        );
        Assert.Equal(JobStatusCode.Ready, (await jobs.GetAsync(job.JobRef, ct))?.Status);
    }

    [Fact(DisplayName = "A worker and an alert lookup or control with another ledger's address throws")]
    public async Task A_worker_and_an_alert_with_another_ledgers_address_throw()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("ns"), "eu", ct)).ExitCode);
        var operations = Services.GetRequiredService<IJobs>();
        var alert = new AlertRef(Guid.CreateVersion7(), "zz");

        Assert.Null(await operations.Workers.GetAsync(new WorkerRef(Guid.CreateVersion7(), "eu"), ct));
        await Assert.ThrowsAsync<LedgerMismatchException>(() =>
            operations.Workers.GetAsync(new WorkerRef(Guid.CreateVersion7(), "zz"), ct)
        );
        Assert.Null(await operations.Alerts.GetAsync(new AlertRef(Guid.CreateVersion7(), "eu"), ct));
        await Assert.ThrowsAsync<LedgerMismatchException>(() => operations.Alerts.GetAsync(alert, ct));
        await Assert.ThrowsAsync<LedgerMismatchException>(() => operations.Alerts.AcknowledgeAsync(alert, ct: ct));
        await Assert.ThrowsAsync<LedgerMismatchException>(() => operations.Alerts.ResolveAsync(alert, ct: ct));
    }

    [Fact(DisplayName = "An unnamed ledger refuses every ref addressed by name, and takes the bare one")]
    public async Task An_unnamed_ledger_refuses_every_address_by_name()
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueOnLedgerAsync(ledgerName: null, ct);
        var jobs = Services.GetRequiredService<IJobs>();

        Assert.Equal(job.JobId, (await jobs.GetIdAsync(job.JobRef, ct))?.JobId);
        var thrown = await Assert.ThrowsAsync<LedgerMismatchException>(() => jobs.GetIdAsync(new JobRef(job.JobRef.Value, "eu"), ct));
        Assert.Contains("no name", thrown.Message, StringComparison.Ordinal);
    }

    [Theory(DisplayName = "A ref addressed by this ledger's own ref finds the job, named or not, and another ledger's ref is refused")]
    [InlineData("eu")]
    [InlineData(null)]
    public async Task A_ref_addressed_by_a_ledger_ref_is_judged_by_this_ledgers_ref(string? ledgerName)
    {
        var ct = TestContext.Current.CancellationToken;
        var job = await EnqueueOnLedgerAsync(ledgerName, ct);
        var jobs = Services.GetRequiredService<IJobs>();
        var own = (await jobs.Ledger.GetAsync(ct))!.LedgerRef;
        var other = LedgerRef.New();

        Assert.Equal(job.JobId, (await jobs.GetIdAsync(new JobRef(job.JobRef.Value, own.ToString()), ct))?.JobId);
        var thrown = await Assert.ThrowsAsync<LedgerMismatchException>(() =>
            jobs.GetIdAsync(new JobRef(job.JobRef.Value, other.ToString()), ct)
        );
        Assert.Contains($"is addressed to ledger '{other}', and this database is ledger '{own}'", thrown.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("@", thrown.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A child wait on another ledger's address throws before its latch or deadline is stored")]
    public async Task A_child_wait_with_another_ledgers_address_throws_before_its_latch()
    {
        var ct = TestContext.Current.CancellationToken;
        var parent = await EnqueueOnLedgerAsync("eu", ct);
        var child = await EnqueueOnLedgerAsync("eu", ct);
        var foreign = new EnqueueJobResponse(child.JobId, new JobRef(child.JobRef.Value, "zz"), EnqueueJobAction.Inserted);
        var ctx = new RuntimeJobContext(
            new ClaimedJob(parent.JobId, parent.JobRef, 0, null, 1, null, null, 1, Array.Empty<byte>(), null, DateTime.UtcNow, 0),
            jobName: DurableNamesFirstManifest.Job,
            namespaceName: "unused",
            namespaceId: 0,
            leaseTtlSeconds: 30,
            jobOperations: Services.GetRequiredService<JobsOperations>(),
            signals: Services.GetRequiredService<SignalsOperations>(),
            alerts: Services.GetRequiredService<AlertsOperations>(),
            executionStore: Services.GetRequiredService<ExecutionOperations>(),
            serializers: Services.GetRequiredService<IJobPayloadSerializerRegistry>(),
            locks: Services.GetRequiredService<LocksOperations>(),
            firing: null,
            deadlineAtUtc: null,
            cancellationToken: ct
        );

        await Assert.ThrowsAsync<LedgerMismatchException>(() => ctx.WaitChildAsync(foreign));
        await Assert.ThrowsAsync<LedgerMismatchException>(() => ctx.WaitChildrenAsync([child, foreign], TimeSpan.FromMinutes(5)));

        Assert.Empty(await Db.From<CheckpointEntity>().Where(c => c.JobId == parent.JobId).ToListAsync(ct));
    }

    [Fact(DisplayName = "An outbox requeue or discard naming one ref of another ledger is refused whole and parks nothing")]
    public async Task An_outbox_command_with_one_foreign_ref_is_refused_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("ns"), "eu", ct)).ExitCode);
        var slot = await SeedOutboxSlotAsync(ct);
        var outbox = Services.GetRequiredService<IJobs>().Outbox;
        JobRef[] mixed = [JobRef.New(), new JobRef(Guid.CreateVersion7(), "eu"), new JobRef(Guid.CreateVersion7(), "zz")];

        await Assert.ThrowsAsync<LedgerMismatchException>(() => outbox.RequeueAsync(TestNamespace, mixed, ct: ct));
        await Assert.ThrowsAsync<LedgerMismatchException>(() => outbox.DiscardAsync(TestNamespace, mixed, ct: ct));
        Assert.Empty(await Db.From<CheckpointEntity>().Where(c => c.JobId == slot).ToListAsync(ct));

        Assert.Equal(ControlAction.Accepted, (await outbox.RequeueAsync(TestNamespace, mixed[..2], ct: ct)).Action);
    }

    [Theory(DisplayName = "A host that loaded the ledger before a hand rename meets the row as it is after one refused address")]
    [InlineData("alpha")]
    [InlineData(null)]
    public async Task A_host_meets_a_hand_rename_after_one_refused_address(string? keptAlias)
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("ns"), "alpha", ct)).ExitCode);
        await using var host = await StartHostAsync(ns: null, ledgerName: null, ct);
        await RenameAsync(Assert.Single(await ReadLedgersAsync(ct)).Id, "gamma", keptAlias, ct);
        var jobs = host.Jobs;

        // The loaded copy still answers to the old name until a refused address reads the row.
        Assert.Null(await jobs.GetIdAsync(Address("alpha"), ct));
        await Assert.ThrowsAsync<LedgerMismatchException>(() => jobs.GetIdAsync(Address("zz"), ct));

        Assert.Null(await jobs.GetIdAsync(Address("gamma"), ct));
        if (keptAlias is null)
        {
            await Assert.ThrowsAsync<LedgerMismatchException>(() => jobs.GetIdAsync(Address("alpha"), ct));
        }
        else
        {
            Assert.Null(await jobs.GetIdAsync(Address("alpha"), ct));
        }
    }

    [Fact(DisplayName = "A host that loaded the ledger before a hand rename answers to the new name on the first call")]
    public async Task A_new_name_passes_on_the_first_call()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(0, (await DeployAsync(Unique("ns"), "alpha", ct)).ExitCode);
        await using var host = await StartHostAsync(ns: null, ledgerName: null, ct);
        await RenameAsync(Assert.Single(await ReadLedgersAsync(ct)).Id, "gamma", "alpha", ct);

        Assert.Null(await host.Jobs.GetIdAsync(Address("gamma"), ct));

        var thrown = await Assert.ThrowsAsync<LedgerMismatchException>(() => host.Jobs.GetIdAsync(Address("zz"), ct));
        Assert.Contains("this database is ledger 'gamma'", thrown.Message, StringComparison.Ordinal);
    }

    private static JobRef Address(string ledger) => new(Guid.CreateVersion7(), ledger);

    // Deploys the add-numbers job into a namespace of its own, the ledger named as given, and enqueues one run of it, due
    // in an hour so nothing claims it.
    private async Task<EnqueueJobResponse> EnqueueOnLedgerAsync(string? ledgerName, CancellationToken ct)
    {
        var ns = Unique("ns");
        if (await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == ns).SingleOrDefaultAsync(ct) is null)
        {
            Assert.Equal(0, (await DeployAsync(ns, ledgerName, ct)).ExitCode);
        }

        return await Services
            .GetRequiredService<IJobs>()
            .EnqueueAsync(
                new EnqueueJobRequest(
                    ns,
                    DurableNamesFirstManifest.Job,
                    JobPayload.Json(new TestJobs.AddNumbers(1, 2)),
                    DelaySeconds: 3600
                ),
                ct
            );
    }

    // The namespace's sys.outbox slot as the outbox verbs resolve it: its definition's name and a permanent job.
    private async Task<long> SeedOutboxSlotAsync(CancellationToken ct)
    {
        var definitionId = await Seeder.SeedJobDefinitionAsync(TestNamespaceId, name: "sys.outbox", ct: ct);
        var jobId = await Db.From<JobEntity>()
            .InsertAsync<long>(
                new JobEntity
                {
                    JobRef = Guid.CreateVersion7(),
                    NamespaceId = TestNamespaceId,
                    DefinitionId = definitionId,
                    Kind = JobKindCode.Permanent,
                    InputFormatId = 1,
                    Input = [0],
                    EventRecording = EventRecordingCode.Failures,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                ct
            );
        await Db.From<JobStateEntity>()
            .InsertAsync<long>(
                new JobStateEntity
                {
                    Id = jobId,
                    NamespaceId = TestNamespaceId,
                    Status = JobStatusCode.Ready,
                    Priority = JobPriorityCode.Critical,
                    NextRunAtUtc = DateTime.UtcNow,
                    ExecutionNumber = 1,
                },
                ct
            );
        return jobId;
    }
}
