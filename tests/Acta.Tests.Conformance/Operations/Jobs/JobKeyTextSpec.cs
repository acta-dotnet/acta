using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestJobs;
using Xunit;
using Attempt = Acta.Tests.Conformance.Testing.ClaimedAttempt;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Conformance: a key is any text. Each fact takes two keys of the longest length their column holds, written in a
/// script outside every single-byte code page and differing only in their last character, through one door a key
/// enters by. A database that narrowed, folded or cut a key would hold the two as one.
/// </summary>
[ConformanceSpec(
    "key.any-text",
    "A key in any script is kept and compared exactly at every door",
    Area = "Enqueue",
    Contract = "A key in any script is stored whole and compared exactly: two keys that differ in one character are two jobs, two locks and two alerts."
)]
[Deploys("add-numbers", "job-parent-try-wait-foreign-job")]
public sealed class JobKeyTextSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<JobKeyTextSpec>>
{
    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    [Fact(DisplayName = "Idempotency keys of 128 units that differ in the last character are two jobs, each found by its own key")]
    public async Task Idempotency_keys_in_any_script_are_kept_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var (one, other) = Pair(IdempotencyKey.MaxLength);

        var first = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: one), ct);
        var second = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: other), ct);
        var again = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: $" {one} "), ct);

        Assert.Equal(EnqueueJobAction.Inserted, second.Action);
        Assert.NotEqual(first.JobId, second.JobId);
        Assert.Equal((EnqueueJobAction.Deduplicated, first.JobId), (again.Action, again.JobId));
        Assert.Equal(first.JobId, (await Jobs.GetIdAsync(JobLookup.ByIdempotencyKey(TestNamespace, one), ct))?.JobId);
        Assert.Equal(second.JobId, (await Jobs.GetIdAsync(JobLookup.ByIdempotencyKey(TestNamespace, other), ct))?.JobId);
        Assert.Equal(one, (await Jobs.GetAsync(JobLookup.ById(first.JobId), ct))!.IdempotencyKey);
        Assert.Equal(other, (await Jobs.GetAsync(JobLookup.ById(second.JobId), ct))!.IdempotencyKey);
    }

    [Fact(DisplayName = "Keys that differ by an inner space, a tab, an accent's form or one emoji are each a job of their own")]
    public async Task Each_spelling_of_a_key_is_its_own_job()
    {
        var ct = TestContext.Current.CancellationToken;
        string[] spellings = ["Ana Novak", "AnaNovak", "Ana\u00a0Novak", "Ana  Novak", "café", "café", "😀", "😁"];
        var keys = spellings.Select(Unique).ToArray();

        var jobs = new List<long>();
        foreach (var key in keys)
        {
            jobs.Add(
                (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: key), ct)).JobId
            );
        }

        Assert.Equal(keys.Length, jobs.Distinct().Count());
        for (var i = 0; i < keys.Length; i++)
        {
            Assert.Equal(jobs[i], (await Jobs.GetIdAsync(JobLookup.ByIdempotencyKey(TestNamespace, keys[i]), ct))?.JobId);
            Assert.Equal(keys[i], (await Jobs.GetAsync(JobLookup.ById(jobs[i]), ct))!.IdempotencyKey);
        }
    }

    [Fact(DisplayName = "Correlation keys of 64 units that differ in the last character filter apart")]
    public async Task Correlation_keys_in_any_script_filter_apart()
    {
        var ct = TestContext.Current.CancellationToken;
        var (one, other) = Pair(NameSyntax.DefaultMaxLength);

        var first = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), CorrelationKey: one), ct);
        var second = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), CorrelationKey: other), ct);

        Assert.Equal([first.JobId], await Correlated(one));
        Assert.Equal([second.JobId], await Correlated(other));
        Assert.Equal(one, (await Jobs.GetAsync(JobLookup.ById(first.JobId), ct))!.CorrelationKey);

        async Task<long[]> Correlated(string filter) =>
            [.. (await Jobs.ListAsync(new ListJobsQuery(TestNamespace, CorrelationKey: filter), ct)).Items.Select(j => j.JobId)];
    }

    [Fact(DisplayName = "A child enqueued by its parent's id takes the parent's correlation key of 64 units whole")]
    public async Task A_child_inherits_a_correlation_key_in_any_script_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var (correlation, _) = Pair(NameSyntax.DefaultMaxLength);
        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), CorrelationKey: correlation),
            ct
        );

        var child = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), ParentJobId: parent.JobId), ct);

        Assert.Equal(correlation, (await Jobs.GetAsync(JobLookup.ById(child.JobId), ct))!.CorrelationKey);
    }

    [Fact(DisplayName = "An expired wait on a child names the child's key of 128 units whole in its event")]
    public async Task An_expired_child_wait_names_a_key_in_any_script_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var (name, _) = Pair(IdempotencyKey.MaxLength);

        // A handler names its own children in kebab-case; a key in any script reaches a child through the parent id of a
        // request, so the parent learns of that child from its input.
        var parent = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-parent-try-wait-foreign-job", JobPayload.Json(new TryWaitForeignStart(0, default))),
            ct
        );
        var child = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: name, ParentJobId: parent.JobId),
            ct
        );
        await Jobs.UpdateInputAsync(
            parent.JobRef,
            JobPayload.Json(new TryWaitForeignStart(child.JobId, child.JobRef)),
            "the child to wait for",
            ct: ct
        );
        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(parent, ct));

        await Scenarios.ChildTimeoutSpec.ExpireChildWaitAsync(Db, parent.JobId, child.JobId, ct);
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(parent, ct));

        var expired = await ReadSingleEventAsync(parent.JobId, EventCode.JobWaitExpired, ct);
        Assert.Equal($"The wait for child '{name}' expired.", expired.EventMessage);
        Assert.Equal(name, EventDetail(expired, "name"));
    }

    [Fact(DisplayName = "A batch keeps keys of 128 units that differ in the last character apart, and matches a stored one")]
    public async Task A_batch_keeps_keys_in_any_script_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var (one, other) = Pair(IdempotencyKey.MaxLength);
        var (correlation, _) = Pair(NameSyntax.DefaultMaxLength);
        var stored = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: one), ct);

        var batch = await Jobs.EnqueueJobsAsync(
            [
                new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: other, CorrelationKey: correlation)
                {
                    ConcurrencyKey = other,
                },
                new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), IdempotencyKey: one),
            ],
            ct
        );

        Assert.Equal([EnqueueJobAction.Inserted, EnqueueJobAction.Deduplicated], batch.Jobs.Select(j => j.Action));
        Assert.Equal(stored.JobId, batch.Jobs[1].JobId);
        Assert.NotEqual(stored.JobId, batch.Jobs[0].JobId);
        var inserted = (await Jobs.GetAsync(JobLookup.ById(batch.Jobs[0].JobId), ct))!;
        Assert.Equal((other, correlation, other), (inserted.IdempotencyKey, inserted.CorrelationKey, inserted.ConcurrencyKey));
    }

    [Fact(DisplayName = "A held concurrency key keeps its own job out and lets in the job whose key differs in the last character")]
    public async Task Concurrency_keys_in_any_script_do_not_share_a_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        var (one, other) = Pair(NameSyntax.ExtendedMaxLength);

        // A foreign owner holds the only slot of the first key in the test's namespace, as the runner takes it.
        var locks = Services.GetRequiredService<LocksOperations>();
        var held = (
            await locks.AcquireLockSlotAsync(NamespaceId, one, limit: 1, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)
        ).Token;
        Assert.NotNull(held);

        var kept = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload()) { ConcurrencyKey = one }, ct);
        var free = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload()) { ConcurrencyKey = other }, ct);

        Assert.Equal(RunOnceStatus.Rearmed, await Runtime.RunOnceAsync(kept, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(free, ct));
        await locks.ReleaseLockAsync(NamespaceId, held.Value, ct);
    }

    [Fact(
        DisplayName = "The worker loop keeps a job out while its concurrency key is held and runs the job whose key differs in the last character"
    )]
    public async Task The_worker_loop_claims_by_the_whole_concurrency_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var (one, other) = Pair(NameSyntax.ExtendedMaxLength);
        var (correlation, _) = Pair(NameSyntax.DefaultMaxLength);
        var locks = Services.GetRequiredService<LocksOperations>();
        var held = (
            await locks.AcquireLockSlotAsync(NamespaceId, one, limit: 1, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)
        ).Token;
        Assert.NotNull(held);
        var kept = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), CorrelationKey: correlation) { ConcurrencyKey = one },
            ct
        );
        var free = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "add-numbers", Payload(), CorrelationKey: correlation) { ConcurrencyKey = other },
            ct
        );

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var loop = Runtime.RunLoopAsync(loopCts.Token);
        await SpecWaits.UntilAsync(
            async () =>
                (await Jobs.GetAsync(JobLookup.ById(free.JobId), ct))!.Status == JobStatusCode.Succeeded
                && (await Jobs.GetAsync(JobLookup.ById(kept.JobId), ct))!.ExecutionNumber > 0,
            "The job whose key is free completed and the job whose key is held was claimed.",
            ct
        );
        await loopCts.CancelAsync();
        await loop;

        var bounced = (await Jobs.GetAsync(JobLookup.ById(kept.JobId), ct))!;
        Assert.NotEqual(JobStatusCode.Succeeded, bounced.Status);
        Assert.Equal((one, correlation), (bounced.ConcurrencyKey, bounced.CorrelationKey));
        await locks.ReleaseLockAsync(NamespaceId, held.Value, ct);
    }

    [Fact(
        DisplayName = "A handler's lock on a key of 128 units keeps its own key out and leaves the key that differs in the last character free"
    )]
    public async Task A_handler_lock_in_any_script_holds_its_own_key_only()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = NamespaceId;
        var (one, other) = Pair(NameSyntax.ExtendedMaxLength);
        var locks = Services.GetRequiredService<LocksOperations>();
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload()), ct);
        using var attempt = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            ns,
            "add-numbers",
            enqueued,
            await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct),
            ct
        );

        await attempt.Ctx.RunWithLockAsync($" {one} ", async () =>
        {
            var row = Assert.Single(
                await Db.From<LockEntity>().Where(l => l.NamespaceId == ns && l.Kind == LockKindCode.Lock).ToListAsync(ct)
            );
            Assert.Equal(one, row.Key);
            Assert.Null((await locks.AcquireLockAsync(ns, one, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)).Token);
            var free = (await locks.AcquireLockAsync(ns, other, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)).Token;
            Assert.NotNull(free);
            Assert.True((await locks.ReleaseLockAsync(ns, free.Value, ct)).Released);
        });

        Assert.Empty(await Db.From<LockEntity>().Where(l => l.NamespaceId == ns && l.Kind == LockKindCode.Lock).ToListAsync(ct));
    }

    [Fact(DisplayName = "Lock keys of 128 units that differ in the last character are two locks, and one heartbeat renews both")]
    public async Task Lock_keys_in_any_script_are_two_locks()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = NamespaceId;
        var (one, other) = Pair(NameSyntax.ExtendedMaxLength);
        var locks = Services.GetRequiredService<LocksOperations>();

        var first = (await locks.AcquireLockAsync(ns, one, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)).Token;
        var second = (await locks.AcquireLockAsync(ns, other, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)).Token;
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null((await locks.AcquireLockAsync(ns, one, TimeSpan.FromMinutes(5), ownerJobId: long.MaxValue, ct)).Token);
        Assert.Equal(
            new[] { one, other }.Order(StringComparer.Ordinal),
            (await Db.From<LockEntity>().Where(l => l.NamespaceId == ns && l.Kind == LockKindCode.Lock).ToListAsync(ct))
                .Select(l => l.Key)
                .Order(StringComparer.Ordinal)
        );

        var worker = await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct);
        var leaseTtl = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.LeaseTtlSeconds;
        var answer = await Services
            .GetRequiredService<WorkersOperations>()
            .ExtendWorkerLeasesAsync(new ExtendWorkerLeasesCommand(worker, leaseTtl, false, [], [first.Value, second.Value]), ct);

        Assert.Equal(new[] { first.Value.HoldToken, second.Value.HoldToken }.Order(), answer.RenewedHoldTokens.Order());
        Assert.True((await locks.ReleaseLockAsync(ns, first.Value, ct)).Released);
        Assert.True((await locks.ReleaseLockAsync(ns, second.Value, ct)).Released);
    }

    [Fact(
        DisplayName = "Alert keys of 128 units that differ in the last character are two alerts, and resolving one leaves the other open"
    )]
    public async Task Alert_keys_in_any_script_are_two_alerts()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = NamespaceId;
        var (one, other) = Pair(ActaTextLimits.AlertDeduplicationKey);
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", Payload()), ct);
        using var attempt = await Attempt.ClaimAsync(
            Services,
            TestNamespace,
            ns,
            "add-numbers",
            enqueued,
            await ChaosSpecHelpers.WorkerIdAsync(Db, ns, ct),
            ct
        );

        var first = await attempt.Ctx.AlertAsync("first", "raised", deduplicationKey: one);
        var second = await attempt.Ctx.AlertAsync("second", "raised", deduplicationKey: other);
        var again = await attempt.Ctx.AlertAsync("first", "raised again", deduplicationKey: $" {one} ");

        Assert.NotEqual(first, second);
        Assert.Equal(first, again);
        Assert.Equal(
            new[] { one, other }.Order(StringComparer.Ordinal),
            (await ReadAlertsAsync(ns, ct)).Select(a => a.DeduplicationKey).Order(StringComparer.Ordinal)
        );

        Assert.True(await attempt.Ctx.ResolveAlertAsync(one));
        Assert.NotNull((await Jobs.Alerts.GetAsync(first, ct))!.ResolvedAtUtc);
        Assert.Null((await Jobs.Alerts.GetAsync(second, ct))!.ResolvedAtUtc);
    }

    [Fact(DisplayName = "An outbox row hands the relay its keys in any script as they were staged")]
    public async Task An_outbox_row_keeps_keys_in_any_script_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var table = "acta_outbox_keys_" + TestId;
        await Fixture.ApplyOutboxDdlAsync(table);
        var (idempotency, concurrency) = Pair(IdempotencyKey.MaxLength);
        var (correlation, _) = Pair(NameSyntax.DefaultMaxLength);
        var request = new EnqueueJobRequest(
            TestNamespace,
            "add-numbers",
            Payload(),
            IdempotencyKey: idempotency,
            CorrelationKey: correlation
        )
        {
            ConcurrencyKey = concurrency,
        };

        Assert.Equal((1, 1), await Fixture.StageWithBusinessWriteAsync(table, request, commit: true));

        var row = Assert.Single(
            (await Fixture.OpenOutboxSource(table).ClaimAsync(new ClaimOutboxCommand(Guid.NewGuid(), 10, 180), ct)).Rows
        );
        var rebuilt = OutboxRequestReconstruction.ToRequest(row, 1 << 20);
        Assert.Equal((idempotency, correlation, concurrency), (rebuilt.IdempotencyKey, rebuilt.CorrelationKey, rebuilt.ConcurrencyKey));

        // The relay's enqueue takes the row's keys as the ledger stores them.
        var delivered = await Jobs.EnqueueJobsAsync([rebuilt], ct);
        var job = (await Jobs.GetAsync(JobLookup.ById(delivered.Jobs[0].JobId), ct))!;
        Assert.Equal((idempotency, correlation, concurrency), (job.IdempotencyKey, job.CorrelationKey, job.ConcurrencyKey));
    }

    // Two keys of exactly <paramref name="units"/> UTF-16 code units: the test's token, an inner space, and CJK text that
    // differs only in its last character, so a column that cut the key, or a bind that narrowed it, leaves one key.
    private (string One, string Other) Pair(int units)
    {
        var head = Unique("k") + " ";
        var body = new string('注', units - head.Length - 1);
        return (head + body + '文', head + body + '本');
    }

    private static JobPayload Payload() => JobPayload.Json(new AddNumbers(1, 2));
}
