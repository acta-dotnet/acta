using System.Data;
using System.Data.Common;
using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// The full direct caller-transaction enqueue contract, beyond the commit/rollback smoke: typed and
/// call overloads reach the transactional store path, deduplicated outcomes are provisional,
/// structurally invalid transactions (null, detached/disposed, wrong provider, closed connection) are
/// rejected before any command, an enqueue rejection requires full caller rollback with no Acta retry,
/// no transactional enqueue publishes a worker wakeup, and Acta neither commits nor rolls back the
/// caller's transaction. Provider-specific preparation lives in the per-provider spec heads.
/// </summary>
[ConformanceSpec(
    "enqueue-jobs.transactional-contract",
    "Transactional enqueue is provisional, validated, wake-free, and caller-owned",
    Area = "Enqueue",
    Contract = "Every transactional enqueue overload joins the caller transaction, rejects invalid transactions, publishes no wakeup, and leaves completion to the caller."
)]
[Deploys("add-numbers")]
public sealed class EnqueueJobTransactionalSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<EnqueueJobTransactionalSpec>>
{
    private const string ProbeTable = "acta_txn_contract_probe";

    private readonly RecordingWakeup _wakeup = new();

    // Enqueue-only: RunAsWorker keeps the deploy so the per-test namespace is registered (enqueue
    // resolves it), but the claim/execute loop is never started - identical to EnqueueJobsSpec.
    protected override bool RunAsWorker => true;

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        // Register the recording wakeup before AddActa's TryAddSingleton so the no-wake fact can observe
        // that a transactional enqueue publishes nothing while an owned enqueue publishes one.
        services.AddSingleton<IWorkerWakeup>(_wakeup);
        base.ConfigureServices(services, testNamespace);
    }

    [Fact(DisplayName = "Typed and call transactional overloads persist and vanish with the caller transaction")]
    public async Task Typed_and_call_overloads_reach_the_transactional_store_path()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var conn = await Db.OpenConnectionAsync(ct);

        // Rows are looked up by job_ref, not by id, and on the rolled-back half that is load-bearing
        // rather than stylistic. The id is a database counter; the ref is a UUIDv7 this process minted
        // for this job and nothing else will ever carry it. Those differ exactly when a transaction
        // rolls back on SQLite: sqlite_sequence is an ordinary table, so AUTOINCREMENT's counter is
        // rolled back with everything else and the next insert is handed the same id - a concurrent
        // spec's committed job then occupies it, and an absence-by-id assertion reads that stranger as
        // this job surviving its rollback. Postgres and SQL Server sequences are non-transactional and
        // burn the value, which is why this only ever failed on the SQLite head. The contract is
        // untouched by any of that: what must not survive a rollback is THIS job, and the ref is the
        // only handle that means this job.
        var (typedCommitted, callCommitted) = await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                var typed = (await Jobs.EnqueueAsync(tx, new AddNumbers(2, 3), ct: ct)).JobRef.Value;
                var call = (await Jobs.EnqueueAsync(tx, TestJobsManifest.AddNumbers(new AddNumbers(4, 5)), ct: ct)).JobRef.Value;
                await tx.CommitAsync(ct);
                return (typed, call);
            },
            ct
        );

        Assert.NotNull(await Db.From<JobEntity>().Where(j => j.JobRef == typedCommitted).SingleOrDefaultAsync(ct));
        Assert.NotNull(await Db.From<JobEntity>().Where(j => j.JobRef == callCommitted).SingleOrDefaultAsync(ct));

        var (typedRolledBack, callRolledBack) = await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                var typed = (await Jobs.EnqueueAsync(tx, new AddNumbers(6, 7), ct: ct)).JobRef.Value;
                var call = (await Jobs.EnqueueAsync(tx, TestJobsManifest.AddNumbers(new AddNumbers(8, 9)), ct: ct)).JobRef.Value;
                await tx.RollbackAsync(ct);
                return (typed, call);
            },
            ct
        );

        Assert.Null(await Db.From<JobEntity>().Where(j => j.JobRef == typedRolledBack).SingleOrDefaultAsync(ct));
        Assert.Null(await Db.From<JobEntity>().Where(j => j.JobRef == callRolledBack).SingleOrDefaultAsync(ct));
    }

    [Fact(DisplayName = "A batch of typed requests persists and vanishes with the caller transaction")]
    public async Task A_batch_of_typed_requests_follows_the_caller_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("txn-typed-batch");
        IReadOnlyList<EnqueueJobRequest> requests =
        [
            Jobs.CreateRequest(new AddNumbers(2, 3), o => o.IdempotencyKey($"add-numbers:{key}")),
            Jobs.CreateRequest(TestJobsManifest.AddNumbers(new AddNumbers(4, 5))),
        ];

        await using var conn = await Db.OpenConnectionAsync(ct);

        // One list serves both transactions: a request holds nothing of the enqueue that sent it.
        var rolledBack = await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                var sent = (await Jobs.EnqueueJobsAsync(tx, requests, ct)).Jobs;
                await tx.RollbackAsync(ct);
                return sent;
            },
            ct
        );
        Assert.Equal(requests.Count, rolledBack.Count);
        foreach (var job in rolledBack)
        {
            Assert.Null(await Db.From<JobEntity>().Where(j => j.JobRef == job.JobRef.Value).SingleOrDefaultAsync(ct));
        }

        var committed = await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                var sent = (await Jobs.EnqueueJobsAsync(tx, requests, ct)).Jobs;
                await tx.CommitAsync(ct);
                return sent;
            },
            ct
        );
        Assert.All(committed, job => Assert.Equal(EnqueueJobAction.Inserted, job.Action));
        Assert.Equal(new AddNumbers(2, 3), await Jobs.GetInputAsync<AddNumbers>(committed[0].JobRef, ct));
        Assert.Equal(new AddNumbers(4, 5), await Jobs.GetInputAsync<AddNumbers>(committed[1].JobRef, ct));
        Assert.Equal($"add-numbers:{key}", (await Jobs.GetAsync(committed[0].JobRef, ct))!.IdempotencyKey);
    }

    [Fact(DisplayName = "A deduplicated transactional outcome is provisional so rollback leaves no durable row")]
    public async Task Deduplicated_outcomes_are_provisional()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("txn-dedup");

        await using var conn = await Db.OpenConnectionAsync(ct);

        await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                var inserted = await Jobs.EnqueueAsync(tx, Request(key: key), ct);
                Assert.Equal(EnqueueJobAction.Inserted, inserted.Action);

                // The second enqueue sees the first row uncommitted on the same connection, so it dedupes.
                var deduplicated = await Jobs.EnqueueAsync(tx, Request(key: key), ct);
                Assert.Equal(EnqueueJobAction.Deduplicated, deduplicated.Action);
                Assert.Equal(inserted.JobId, deduplicated.JobId);

                await tx.RollbackAsync(ct);
            },
            ct
        );

        // The provisional identity never became durable.
        Assert.Null(await Db.From<JobEntity>().Where(j => j.IdempotencyKey == key).SingleOrDefaultAsync(ct));

        // A re-enqueue after rollback inserts a fresh row - the earlier dedupe left nothing behind.
        await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                var reinserted = await Jobs.EnqueueAsync(tx, Request(key: key), ct);
                Assert.Equal(EnqueueJobAction.Inserted, reinserted.Action);
                await tx.CommitAsync(ct);
            },
            ct
        );

        Assert.NotNull(await Db.From<JobEntity>().Where(j => j.IdempotencyKey == key).SingleOrDefaultAsync(ct));
    }

    [Fact(DisplayName = "An enqueue of a key an open transaction holds waits for its commit and returns that job")]
    public async Task Same_key_waits_for_the_holder_and_returns_its_job()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var key = Unique("txn-same-key");

        await using var conn = await Db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var winner = await Jobs.EnqueueAsync(tx, Request(key: key), ct);

        var waiter = Jobs.EnqueueAsync(Request(key: key), ct);
        await Task.Delay(500, ct);
        Assert.False(waiter.IsCompleted, "the second enqueue did not wait on the open key");
        await tx.CommitAsync(ct);
        var outcome = await waiter;

        Assert.Equal((EnqueueJobAction.Deduplicated, winner.JobId), (outcome.Action, outcome.JobId));
    }

    [Fact(DisplayName = "An enqueue of another key never waits on an open transaction, even when its key sorts next")]
    public async Task Another_key_never_waits_on_an_open_transaction()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        // Keys in ascending order, as business keys usually come: the second falls in the gap above the first,
        // which a range lock on the first key's probe would hold until commit.
        var prefix = Unique("txn-next-key");

        await using var conn = await Db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await Jobs.EnqueueAsync(tx, Request(key: prefix + "-1"), ct);

        var other = Jobs.EnqueueAsync(Request(key: prefix + "-2"), ct);
        // The transaction stays open until the fact ends, so an enqueue that waited on it would never return.
        var first = await Task.WhenAny(other, Task.Delay(SpecWaits.Gate, ct));
        Assert.True(first == other, "the enqueue of another key waited on the open transaction");
        Assert.Equal(EnqueueJobAction.Inserted, (await other).Action);
    }

    [Fact(DisplayName = "A key an open transaction holds stalls the writes that wait on it, while other keys and unkeyed enqueues land")]
    public async Task A_held_key_stalls_only_its_own_enqueues()
    {
        SkipOnSqlite();
        var ct = TestContext.Current.CancellationToken;
        var held = Unique("txn-held");

        await using var conn = await Db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var winner = await Jobs.EnqueueAsync(tx, Request(key: held), ct);

        // Two enqueues of the held key each take a keyed writer and wait on the key.
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = Jobs.EnqueueAsync(Request(key: held), giveUp.Token);
        var waiter = Jobs.EnqueueAsync(Request(key: held), ct);
        await LockWaitProbe.WaitAsync(Db, "enqueue_job", LockWait.Row, 2, Task.WhenAny(cancelled, waiter), ct);

        // The transaction stays open until these return, so they land only through the writers the held key leaves
        // free: other keys through the spare keyed writers, unkeyed enqueues through their own.
        var keyed = Enumerable.Range(0, 32).Select(i => Jobs.EnqueueAsync(Request(key: $"{held}-{i}"), ct)).ToArray();
        var unkeyed = Enumerable.Range(0, 16).Select(_ => Jobs.EnqueueAsync(Request(), ct)).ToArray();
        var landed = await Task.WhenAll([.. keyed, .. unkeyed]).WaitAsync(SpecWaits.Gate, ct);
        Assert.All(landed, outcome => Assert.Equal(EnqueueJobAction.Inserted, outcome.Action));

        // A caller of the held key that gives up is answered; the other waits for the commit and takes its job.
        await giveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(SpecWaits.Gate, ct));
        await tx.CommitAsync(ct);
        var outcome = await waiter.WaitAsync(SpecWaits.Gate, ct);
        Assert.Equal((EnqueueJobAction.Deduplicated, winner.JobId), (outcome.Action, outcome.JobId));
    }

    [Fact(DisplayName = "A null transaction throws ArgumentNullException before any work")]
    public async Task Null_transaction_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await Jobs.EnqueueAsync((DbTransaction)null!, Request(), ct));
    }

    [Fact(
        DisplayName = "A detached transaction is rejected with the shared committed-rolled-back-or-disposed message and a disposed one also fails"
    )]
    public async Task Detached_or_disposed_transaction_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var conn = await Db.OpenConnectionAsync(ct);

        // A detached transaction reports no connection, so it surfaces the shared message that enumerates
        // committed, rolled back, or disposed rather than a state-specific one. Modeled with a null
        // connection because a real provider transaction either keeps its connection or throws its own
        // disposed error, so this is the only deterministic way to reach Acta's detached branch.
        await using (var detached = new WrappingCallerTransaction(null))
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(async () => await Jobs.EnqueueAsync(detached, Request(), ct));
            Assert.Equal("transaction", ex.ParamName);
            Assert.Contains("committed, rolled back, or disposed", ex.Message, StringComparison.Ordinal);
        }

        // A real disposed transaction also fails: some providers surface their own disposed error from the
        // connection accessor before Acta inspects it, so assert only that it is rejected. The helper disposes the
        // transaction it returns.
        var disposed = await InCallerTransactionAsync(conn, Task.FromResult, ct);
        await Assert.ThrowsAnyAsync<Exception>(async () => await Jobs.EnqueueAsync(disposed, Request(), ct));
    }

    [Fact(DisplayName = "A transaction bound to a foreign provider connection is rejected as a provider mismatch")]
    public async Task Wrong_provider_transaction_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var foreign = new ForeignCallerConnection(ConnectionState.Open);
        await using var tx = new WrappingCallerTransaction(foreign);

        var ex = await Assert.ThrowsAsync<ArgumentException>(async () => await Jobs.EnqueueAsync(tx, Request(), ct));
        Assert.Equal("transaction", ex.ParamName);
        Assert.Contains("provider", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A transaction on a closed connection of the right provider is rejected as not open")]
    public async Task Closed_connection_transaction_is_rejected()
    {
        var ct = TestContext.Current.CancellationToken;

        // A real provider connection (so the provider match passes) that has been closed, wrapped so the
        // transaction still reports it - the connection-not-open branch fires before any command.
        await using var conn = await Db.OpenConnectionAsync(ct);
        await conn.CloseAsync();
        await using var tx = new WrappingCallerTransaction(conn);

        var ex = await Assert.ThrowsAsync<ArgumentException>(async () => await Jobs.EnqueueAsync(tx, Request(), ct));
        Assert.Equal("transaction", ex.ParamName);
        Assert.Contains("not open", ex.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "An enqueue rejection inside the caller transaction requires full caller rollback and persists nothing")]
    public async Task Enqueue_rejection_requires_full_caller_rollback()
    {
        var ct = TestContext.Current.CancellationToken;
        var marker = Unique("txn-reject");

        await using var conn = await Db.OpenConnectionAsync(ct);
        var probe = await Fixture.EnsureBusinessProbeTableAsync(conn, Schema.SchemaName, ProbeTable);

        var dupKey = Unique("txn-batch-dup");
        await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                await InsertBusinessRowAsync(conn, tx, probe, marker, ct);

                // A same-batch duplicate idempotency key is a deterministic pre-SQL rejection. Acta throws
                // the translated type once (no retry) and the caller must roll back the whole transaction.
                IReadOnlyList<EnqueueJobRequest> batch = [Request(key: dupKey), Request(key: dupKey)];
                await Assert.ThrowsAsync<DuplicateIdempotencyKeyInBatchException>(async () => await Jobs.EnqueueJobsAsync(tx, batch, ct));

                await tx.RollbackAsync(ct);
            },
            ct
        );

        Assert.Equal(0, await CountBusinessRowsAsync(conn, probe, marker, ct));
        var jobCount = await Db.From<JobEntity>().Where(j => j.IdempotencyKey == dupKey).CountAsync(ct);
        Assert.Equal(0, jobCount);
    }

    [Fact(DisplayName = "A transactional enqueue publishes no wakeup while the owned path publishes one")]
    public async Task Transactional_enqueue_publishes_no_wakeup()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var conn = await Db.OpenConnectionAsync(ct);

        var before = _wakeup.Count;
        await InCallerTransactionAsync(
            conn,
            async tx =>
            {
                await Jobs.EnqueueAsync(tx, Request(), ct);
                await tx.CommitAsync(ct);
            },
            ct
        );
        Assert.Equal(before, _wakeup.Count);

        // Control: the Acta-owned enqueue of a due job publishes exactly one wakeup, proving the seam works.
        await Jobs.EnqueueAsync(Request(), ct);
        Assert.True(_wakeup.Count > before);
    }

    private void SkipOnSqlite()
    {
        if (Services.GetRequiredService<ISqlDialect>().Provider == DbProvider.Sqlite)
        {
            Assert.Skip("SQLite has one writer: a second enqueue waits for any open transaction.");
        }
    }

    private EnqueueJobRequest Request(string jobName = "add-numbers", string? key = null)
    {
        var serializers = Services.GetRequiredService<IJobPayloadSerializerRegistry>();
        var payload = serializers.Resolve(JobPayloadFormat.Json.Id).Serialize(new AddNumbers(1, 1));
        return new EnqueueJobRequest(TestNamespace, jobName, payload, IdempotencyKey: key);
    }

    private static async Task InsertBusinessRowAsync(DbConnection conn, DbTransaction tx, string probe, string marker, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"INSERT INTO {probe} (marker) VALUES (@marker)";
        var p = cmd.CreateParameter();
        p.ParameterName = "@marker";
        p.Value = marker;
        cmd.Parameters.Add(p);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> CountBusinessRowsAsync(DbConnection conn, string probe, string marker, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {probe} WHERE marker = @marker";
        var p = cmd.CreateParameter();
        p.ParameterName = "@marker";
        p.Value = marker;
        cmd.Parameters.Add(p);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    // Records every published wakeup so the no-wake fact can compare counts across a transactional and an
    // owned enqueue. The wait side is never exercised in an enqueue-only spec.
    private sealed class RecordingWakeup : IWorkerWakeup
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.CompletedTask;
        }

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
            throw new NotSupportedException("Enqueue-only spec never waits on a wakeup.");
    }
}

/// <summary>
/// A minimal foreign <see cref="DbConnection"/> for the transactional-enqueue structural-rejection facts:
/// its concrete type matches no configured Acta provider, so the caller-transaction validation rejects it
/// as a provider mismatch. <see cref="State"/> is the only member the validation reads; the rest throw.
/// </summary>
internal sealed class ForeignCallerConnection(ConnectionState state) : DbConnection
{
    public override ConnectionState State => state;

    [System.Diagnostics.CodeAnalysis.AllowNull]
    public override string ConnectionString { get; set; } = "";

    public override string Database => "";

    public override string DataSource => "";

    public override string ServerVersion => "";

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Close() { }

    public override void Open() => throw new NotSupportedException();

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}

/// <summary>
/// A <see cref="DbTransaction"/> that reports whatever connection it was handed, used to reach the
/// caller-transaction validation branches that a real provider transaction cannot construct in a test:
/// a foreign-provider connection, and a right-provider connection that has been closed. Commit and
/// rollback are no-ops - the validation fails before any of that is reached.
/// </summary>
internal sealed class WrappingCallerTransaction(DbConnection? connection) : DbTransaction
{
    protected override DbConnection? DbConnection => connection;

    public override IsolationLevel IsolationLevel => IsolationLevel.Unspecified;

    public override void Commit() { }

    public override void Rollback() { }
}
