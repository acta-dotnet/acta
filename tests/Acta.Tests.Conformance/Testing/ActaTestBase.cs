using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Root test base for the append-only Testing model. Each test instance gets a fresh DI
/// <see cref="IServiceProvider"/> and a unique <see cref="TestNamespace"/> name; the shared
/// <c>acta_test</c> schema is bootstrapped once per process.
/// </summary>
/// <remarks>
/// Row cleanup is intentional non-behavior: tests leave their rows behind so accumulated state is
/// inspectable after the run. Reset is an explicit operator action via
/// <c>DatabaseSetup.ResetActaTestSchema</c>.
/// </remarks>
public abstract class ActaTestBase<TFixture> : IAsyncLifetime
    where TFixture : IConformanceFixture, new()
{
    protected TFixture Fixture { get; } = new();

    protected IIntegrationSchema Schema { get; private set; } = null!;

    protected string TestNamespace { get; private set; } = null!;

    /// <summary>
    /// Per-test identity token (12 hex chars, 48 random bits). Suffixes <see cref="TestNamespace"/>
    /// and every <see cref="Unique"/>, so all rows a test leaves behind are joinable by one token.
    /// </summary>
    protected string TestId { get; private set; } = null!;

    protected IServiceProvider Services { get; private set; } = null!;

    /// <summary>
    /// The per-test production database session used by Acta's table reader: reads via <c>From&lt;T&gt;</c>,
    /// writes via <c>InsertAsync</c> / <c>UpdateOnlyAsync</c> / <c>DeleteAsync</c>.
    /// </summary>
    private protected IDbSession Db => Services.GetRequiredService<IDbSession>();

    /// <summary>
    /// Whether the spec class runs on a schema of its own (<see cref="ClassSchema"/>) rather than the shared one. A race
    /// spec with deadlock retry off proves its own operations never deadlock each other, and on the shared schema a
    /// deadlock with an unrelated spec would fail it too.
    /// </summary>
    protected virtual bool OwnSchema => false;

    /// <summary>
    /// Whether the spec class runs on a schema of its own on every provider, SQLite included: a spec that names a ledger
    /// or counts its rows, which every other spec's deploy shares in the shared schema.
    /// </summary>
    protected virtual bool OwnLedger => false;

    public async ValueTask InitializeAsync()
    {
        Schema = await EnsureSchemaAsync(Fixture);

        TestId = Random.Shared.NextInt64(1L << 48).ToString("x12", CultureInfo.InvariantCulture);
        TestNamespace = ActaTestNames.CreateNamespace(GetType(), TestContext.Current.TestMethod?.MethodName, TestId);

        var services = new ServiceCollection();
        ConfigureServices(services, TestNamespace);
        Services = services.BuildServiceProvider(validateScopes: true);

        await AfterInitializeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await BeforeDisposeAsync();

        if (Services is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync();
        }
        else if (Services is IDisposable disposable)
        {
            disposable.Dispose();
        }

        // Intentionally no row cleanup.
    }

    /// <summary>
    /// Installs the schema every concrete spec class in <paramref name="specs"/> runs on, through the call its facts make, so
    /// its first fact finds the schema ready. Each class answers on an instance no constructor ran, so its
    /// <see cref="OwnSchema"/> and <see cref="OwnLedger"/> answer from the class alone.
    /// </summary>
    internal static async ValueTask EnsureSchemasAsync(Assembly specs)
    {
        var classes = specs
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.ContainsGenericParameters && t.IsSubclassOf(typeof(ActaTestBase<TFixture>)))
            .Select(t => (ActaTestBase<TFixture>)RuntimeHelpers.GetUninitializedObject(t))
            .ToList();
        var fixture = new TFixture();
        IIntegrationSchema shared;
        try
        {
            shared = await ActaSharedDatabase.EnsureReadyAsync(fixture);
        }
        catch (Exception)
        {
            // A skip or an unreachable server ends the pass: each class installs on its first fact and reports there.
            return;
        }

        // One at a time: TestDdl serializes each server's install anyway, and SQLite has one writer.
        foreach (var spec in classes)
        {
            if (!spec.OwnSchema && !spec.OwnLedger)
            {
                continue;
            }

            try
            {
                await ClassSchema.EnsureReadyAsync(fixture, shared, spec.GetType(), ownLedger: spec.OwnLedger);
            }
            catch (Exception)
            {
                // This class installs again on its first fact and reports its failure there; the rest still warm up.
            }
        }
    }

    private async ValueTask<IIntegrationSchema> EnsureSchemaAsync(TFixture fixture)
    {
        var shared = await ActaSharedDatabase.EnsureReadyAsync(fixture);
        return OwnSchema || OwnLedger ? await ClassSchema.EnsureReadyAsync(fixture, shared, GetType(), ownLedger: OwnLedger) : shared;
    }

    /// <summary>
    /// Per-test needle: <c>{name}-{TestId}</c>. Mandatory for GLOBAL keyspaces
    /// (e.g. <c>locks.lock_key</c>, which carries no namespace); preferred over ad-hoc Guids
    /// anywhere a test needs a unique name or key (idempotency keys, extra namespaces), since the shared token
    /// makes every row a test leaves behind joinable.
    /// </summary>
    protected string Unique(string name) => name + "-" + TestId;

    /// <summary>
    /// Override to register services in the per-test DI container. Default is an empty container.
    /// </summary>
    protected virtual void ConfigureServices(IServiceCollection services, string testNamespace) { }

    /// <summary>Override to run extra setup after <see cref="Services"/> is built.</summary>
    protected virtual ValueTask AfterInitializeAsync() => ValueTask.CompletedTask;

    /// <summary>Override to run extra teardown before <see cref="Services"/> is disposed.</summary>
    protected virtual ValueTask BeforeDisposeAsync() => ValueTask.CompletedTask;

    /// <summary>
    /// Runs <paramref name="body"/> in a transaction of the spec's own on <paramref name="connection"/>; the body commits
    /// or rolls it back. Acta never retries inside a caller's transaction: on SQLite's shared file BEGIN IMMEDIATE gives
    /// up on the write lock after its busy timeout, and on CockroachDB and YugabyteDB concurrent test DDL can abort a
    /// caller transaction with 40001; that attempt is rolled back whole and repeated until <see cref="SpecWaits.Converge"/>.
    /// PostgreSQL and SQL Server never repeat here: their deadlock censuses count every conflict.
    /// </summary>
    private protected async Task<T> InCallerTransactionAsync<T>(
        DbConnection connection,
        Func<DbTransaction, Task<T>> body,
        CancellationToken ct
    )
    {
        var dialect = Services.GetRequiredService<ISqlDialect>();
        var retryTransient =
            dialect.Provider == DbProvider.Sqlite
            || (dialect.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer != PgServer.PostgreSql);
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var transaction = await connection.BeginTransactionAsync(ct);
                return await body(transaction);
            }
            catch (Exception ex) when (retryTransient && dialect.IsTransientConflict(ex) && waited.Elapsed < SpecWaits.Converge)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), ct);
            }
        }
    }

    /// <inheritdoc cref="InCallerTransactionAsync{T}(DbConnection, Func{DbTransaction, Task{T}}, CancellationToken)"/>
    private protected Task InCallerTransactionAsync(DbConnection connection, Func<DbTransaction, Task> body, CancellationToken ct) =>
        InCallerTransactionAsync(
            connection,
            async transaction =>
            {
                await body(transaction);
                return true;
            },
            ct
        );

    // Thin reads over Acta's From<T> table reader shared by every spec so they aren't copy-pasted. The
    // shared acta_test schema is append-only, so isolation is by id / namespace filter.

    private protected async Task<TestJobRow> ReadJobAsync(long jobId, CancellationToken ct)
    {
        var job = await Db.From<JobEntity>().Where(j => j.Id == jobId).SingleOrDefaultAsync(ct);
        Assert.NotNull(job);
        var jobState = await Db.From<JobStateEntity>().Where(r => r.Id == jobId).SingleOrDefaultAsync(ct);
        Assert.NotNull(jobState);
        return new TestJobRow(job!, jobState!);
    }

    private protected async Task<JobStatusCode[]> ReadStatusesAsync(IReadOnlyList<EnqueueJobResponse> jobs, CancellationToken ct)
    {
        var statuses = new JobStatusCode[jobs.Count];
        for (var i = 0; i < jobs.Count; i++)
        {
            statuses[i] = (await ReadJobAsync(jobs[i].JobId, ct)).Status;
        }

        return statuses;
    }

    private protected async Task<EventEntity> ReadLatestEventAsync(long jobId, EventCode code, CancellationToken ct)
    {
        var rows = await Db.From<EventEntity>()
            .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId && e.EventCode == code)
            .ToListAsync(ct);
        Assert.NotEmpty(rows);
        return rows.InStampOrder().Last();
    }

    private protected async Task<EventEntity> ReadSingleEventAsync(long jobId, EventCode code, CancellationToken ct)
    {
        var rows = await Db.From<EventEntity>()
            .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId && e.EventCode == code)
            .ToListAsync(ct);
        return Assert.Single(rows);
    }

    protected async Task<int> CountEventsAsync(long jobId, EventCode code, CancellationToken ct)
    {
        return await Db.From<EventEntity>()
            .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId && e.EventCode == code)
            .CountAsync(ct);
    }

    /// <summary>How many of the job's attempts yielded with <paramref name="outcome"/> (rescheduled, slept, suspended, paused, cancelled).</summary>
    protected async Task<int> CountYieldedAsync(long jobId, string outcome, CancellationToken ct) =>
        (
            await Db.From<EventEntity>()
                .Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId && e.EventCode == EventCode.JobExecutionYielded)
                .ToListAsync(ct)
        ).Count(e => EventDetail(e, "outcome") == outcome);

    /// <summary>How many of the job's events record <paramref name="reason"/> in their details.</summary>
    protected async Task<int> CountReasonAsync(long jobId, string reason, CancellationToken ct) =>
        (await Db.From<EventEntity>().Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId).ToListAsync(ct)).Count(e =>
            EventDetail(e, "reason") == reason
        );

    /// <summary>The named text fact of an event's JSON details, or null when it records none.</summary>
    private protected static string? EventDetail(EventEntity e, string name) => EventDetails.Read(e.DetailsFormatId, e.Details, name);

    protected async Task<int> CountVariableAsync(long jobId, string name, CancellationToken ct)
    {
        return await Db.From<CheckpointEntity>()
            .Where(v => v.JobId == jobId && v.Kind == CheckpointKindCode.Variable && v.CheckpointName == name)
            .CountAsync(ct);
    }

    private protected async Task<IReadOnlyList<CheckpointEntity>> ReadSignalsAsync(long jobId, CancellationToken ct)
    {
        return await Db.From<CheckpointEntity>()
            .Where(s => s.JobId == jobId && (s.Kind == CheckpointKindCode.Signal || s.Kind == CheckpointKindCode.Child))
            .ToListAsync(ct);
    }

    private protected async Task<IReadOnlyList<AlertEntity>> ReadAlertsAsync(int namespaceId, CancellationToken ct)
    {
        return await Db.From<AlertEntity>().Where(a => a.NamespaceId == namespaceId).ToListAsync(ct);
    }

    /// <summary>
    /// One past the latest execution number recorded against <paramref name="jobId"/>: the attempt the job's next
    /// execution would be. Specs standing in for a projected recovery pass it where the real <c>sys.alerts</c>
    /// projector passes the success's execution number, so the alert store's projection mark guard sees a later
    /// attempt than anything the row has absorbed.
    /// </summary>
    private protected async Task<long> NextExecutionNumberAsync(long jobId, CancellationToken ct)
    {
        var events = await Db.From<EventEntity>().Where(e => e.EntityCode == EntityCode.Job && e.EntityId == jobId).ToListAsync(ct);
        return (events.Max(e => e.ExecutionNumber) ?? 0) + 1L;
    }
}

/// <summary>
/// Test-side composite of one job's split rows: the identity/input row and its 1:1 jobs_state row.
/// Exposes a flat property surface so specs keep asserting job.Status / job.LeasedByWorkerId
/// without caring which physical row carries it.
/// </summary>
internal sealed record TestJobRow(JobEntity Job, JobStateEntity JobState)
{
    public long Id => Job.Id;
    public Guid JobRef => Job.JobRef;
    public int NamespaceId => Job.NamespaceId;
    public int DefinitionId => Job.DefinitionId;
    public int? TenantId => Job.TenantId;
    public long? ParentJobId => Job.ParentJobId;
    public long? LineageRootJobId => Job.LineageRootJobId;
    public string? IdempotencyKey => Job.IdempotencyKey;
    public string? CorrelationKey => Job.CorrelationKey;
    public string? ConcurrencyKey => Job.ConcurrencyKey;
    public byte InputFormatId => Job.InputFormatId;
    public EventRecordingCode EventRecording => Job.EventRecording;
    public DateTime CreatedAtUtc => Job.CreatedAtUtc;
    public JobStatusCode Status => JobState.Status;
    public JobPriorityCode Priority => JobState.Priority;
    public long? LanePosition => JobState.LanePosition;
    public DateTime? NextRunAtUtc => JobState.NextRunAtUtc;
    public long ExecutionNumber => JobState.ExecutionNumber;
    public int FailureCount => JobState.FailureCount;
    public DateTime? RetentionUntilUtc => JobState.RetentionUntilUtc;
    public DateTime ModifiedAtUtc => JobState.ModifiedAtUtc;
    public long Version => JobState.Version;
    public int? LeasedByWorkerId => JobState.LeasedByWorkerId;
    public DateTime? LeaseExpiresAtUtc => JobState.LeaseExpiresAtUtc;
}
