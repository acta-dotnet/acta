using System.Text.Json;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Acta.Tests.Conformance.Engine.Outbox;

/// <summary>
/// Shared setup for the relay handoff-boundary integration specs: a live Acta ledger (a running worker
/// namespace with the <c>echo</c> route registered) plus a live per-test external-outbox source table.
/// Crash-window specs drive <see cref="OutboxRelay"/> directly with a failure-injecting store or
/// target seam (<see cref="HookedOutboxStore"/> / <see cref="HookedJobSubmission"/>), the composition the
/// wired <c>sys.outbox</c> job uses in production. Declares no <c>[Fact]</c> so it is not itself a
/// candidate contract spec; each concrete spec adds its own metadata and guarantees.
/// </summary>
[Deploys("echo", "lane-step")]
public abstract class OutboxRelayIntegrationBase : ActaRuntimeTestBase<ConformanceFixture, JobsOf<OutboxRelayIntegrationBase>>
{
    private protected string SourceTable { get; private set; } = null!;

    private protected IDbSession SourceConnection { get; private set; } = null!;

    private protected OutboxOperations.Source SourceStore { get; private set; } = null!;

    private protected int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    protected override async ValueTask AfterInitializeAsync()
    {
        await base.AfterInitializeAsync();
        SourceTable = "acta_outbox_hb_" + TestId;
        await Fixture.ApplyOutboxDdlAsync(SourceTable);
        SourceConnection = (IDbSession)Fixture.CreateOutboxConnection(SourceTable);
        SourceStore = OutboxOperations.OpenSource(SourceConnection);
    }

    private protected int MaxInlinePayloadBytes =>
        Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.MaxInlinePayloadBytes;

    private protected JobsOperations OwnedSubmission => Services.GetRequiredService<JobsOperations>();

    private protected static OutboxRelay Relay(OutboxOperations.Source store, JobsOperations target) => new(store, target);

    private protected OutboxRelayTickOptions TickOptions(int quarantineThreshold = 5, int leaseTtlSeconds = 180, int? maxPayload = null) =>
        new(SourceTable, quarantineThreshold, leaseTtlSeconds, maxPayload ?? MaxInlinePayloadBytes);

    // A due producer row targeting the registered echo route in this test's namespace, staged in the past
    // so the claim predicate is satisfied without waiting.
    private protected OutboxSeed EchoRow(
        string? idempotencyKey,
        string? jobName = null,
        string? jobNamespace = null,
        byte status = 10,
        int failureCount = 0,
        string? meta = null,
        byte[]? data = null,
        byte inputFormatId = 1
    )
    {
        var when = DateTime.UtcNow.AddMinutes(-5);
        return new OutboxSeed(
            JobRef: Guid.NewGuid(),
            JobNamespace: jobNamespace ?? TestNamespace,
            JobName: jobName ?? "echo",
            InputFormatId: inputFormatId,
            Input: data ?? EchoJson(),
            IdempotencyKey: idempotencyKey,
            PriorityCode: null,
            CreatedAtUtc: when,
            NextAttemptAtUtc: when,
            StatusCode: status,
            FailureCount: failureCount,
            Meta: meta
        );
    }

    private protected byte[] EchoJson() =>
        Services
            .GetRequiredService<IJobPayloadSerializerRegistry>()
            .Resolve(JobPayloadFormat.Json.Id)
            .Serialize(new TestJobs.Echo("relayed"))
            .Data.ToArray();

    // Ledger jobs in this test's namespace carrying the given idempotency key: the target side of the
    // (namespace, idempotency key) exactly-once invariant.
    private protected async Task<int> CountLedgerJobsAsync(string idempotencyKey, CancellationToken ct) =>
        await Db.From<JobEntity>().Where(j => j.NamespaceId == NamespaceId && j.IdempotencyKey == idempotencyKey).CountAsync(ct);

    private protected async Task<int> CountLedgerJobsAsync(int namespaceId, string idempotencyKey, CancellationToken ct) =>
        await Db.From<JobEntity>().Where(j => j.NamespaceId == namespaceId && j.IdempotencyKey == idempotencyKey).CountAsync(ct);

    /// <summary>
    /// The idempotency keys of this test's ledger jobs that <paramref name="ours"/> keeps, in the order they landed. A
    /// lane's position orders two jobs that landed inside one step of the database's clock: their stamps are then equal,
    /// and an id promises no order. Jobs of different lanes with one stamp come in no order.
    /// </summary>
    private protected async Task<List<string>> LedgerKeysInLandingOrderAsync(Func<JobEntity, bool> ours, CancellationToken ct)
    {
        var jobs = await Db.From<JobEntity>().Where(j => j.NamespaceId == NamespaceId).ToListAsync(ct);
        var states = await Db.From<JobStateEntity>().Where(r => r.NamespaceId == NamespaceId).ToListAsync(ct);
        var positions = states.ToDictionary(r => r.Id, r => r.LanePosition);
        return
        [
            .. jobs.Where(ours)
                .OrderBy(j => j.CreatedAtUtc)
                .ThenBy(j => positions.GetValueOrDefault(j.Id))
                .ThenBy(j => j.Id)
                .Select(j => j.IdempotencyKey!),
        ];
    }

    // A ledger job stands in for the sys.outbox slot (these specs drive the relay composition directly);
    // the jobs_state row backs the evidence event join.
    private protected async Task<long> SeedSlotJobAsync(CancellationToken ct)
    {
        var (slotJobId, _) = await new ActaTestSeeder(Db).SeedJobAsync(NamespaceId, ct: ct);
        await Db.From<JobStateEntity>()
            .InsertAsync<long>(
                new JobStateEntity
                {
                    Id = slotJobId,
                    NamespaceId = NamespaceId,
                    Status = JobStatus.Ready,
                    Priority = JobPriority.Critical,
                    // Ready carries its due instant the way register_schedules writes the real
                    // slot row; ck_jobs_state_ready_due rejects the pair otherwise.
                    NextRunAtUtc = DateTime.UtcNow,
                    ExecutionNumber = 1,
                },
                ct
            );
        return slotJobId;
    }

    // Parks one operator command by marko on the slot with a fresh command id, as IOutbox parks it, and
    // answers the admission's ControlAction id. Null ids target every quarantined row.
    private protected async Task<byte> ParkAsync(
        long slotJobId,
        string name,
        string reasonMessage,
        IReadOnlyList<Guid>? jobRefs,
        CancellationToken ct
    )
    {
        var payload = new OutboxSignalPayload(Guid.NewGuid(), "marko", reasonMessage, jobRefs);
        var admitted = await Services
            .GetRequiredService<ParkOutboxSignalHandler>()
            .HandleAsync(
                new ParkOutboxSignalCommand(
                    slotJobId,
                    name,
                    ValueFormatId: 1,
                    JsonSerializer.SerializeToUtf8Bytes(payload, OutboxSignalJsonContext.Default.OutboxSignalPayload),
                    StaleBeforeUtc: DateTime.UtcNow.AddHours(-1),
                    ReplaceableValue: null
                ),
                ct
            );
        return admitted.Action;
    }

    /// <summary>
    /// A second Acta container against the same ledger that declares TestJobsManifest under another namespace, so a
    /// route unknown at first resolves once that container's deploy registers it.
    /// </summary>
    private protected ServiceProvider BuildRuntimeFor(string namespaceName)
    {
        var services = new ServiceCollection();
        services.AddActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            j.OverrideNamespace<JobsOf<OutboxRelayIntegrationBase>>(namespaceName);
            j.OverrideNamespace<TestJobs.TestJobsManifest>(namespaceName);
            j.AddWorker<JobsOf<OutboxRelayIntegrationBase>>(w =>
            {
                w.OwnerTeam = "test";
                w.Description = GetType().FullName + ":" + namespaceName;
            });
        });
        services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
        return services.BuildServiceProvider(validateScopes: true);
    }
}
