using System.Text.Json;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Outbox;

/// <summary>
/// Provider-neutral relay policy proven against the real <see cref="OutboxOperations.Source"/> over in-memory rows and a spy
/// target: coalescing, target deduplication, per-group rejection isolation, backoff, quarantine at
/// threshold, immediate malformed quarantine, the bounded tick summary, the time-budgeted tick, and
/// best-effort cancellation release.
/// </summary>
public sealed class OutboxRelayTests
{
    private static OutboxRelayTickOptions Options(int threshold = 5) => new("orders", threshold, 180, 256 * 1024);

    // Each row stages after the one built before it, as a producer inserting them in turn would.
    private static long _staged;

    private static ClaimOutboxRow Row(
        string idempotencyKey,
        string ns = "orders",
        string job = "process",
        int failureCount = 0,
        Guid? id = null,
        byte[]? data = null,
        string? meta = null,
        string? tenant = null
    ) =>
        new(
            id ?? Guid.NewGuid(),
            ns,
            job,
            data is null ? (byte)0 : (byte)1,
            data,
            idempotencyKey,
            null,
            null,
            null,
            null,
            null,
            null,
            tenant,
            meta,
            failureCount,
            Interlocked.Increment(ref _staged)
        );

    [Fact(DisplayName = "A tick summary is stored as exactly its members, in order")]
    public void Stored_summary_json_is_pinned()
    {
        // Peers on other builds read this variable, so its members are a persisted shape.
        var stored = JsonSerializer.Serialize(
            new OutboxTickSummary(2, 1, 1, 5, 3) with
            {
                Requeued = 4,
                Discarded = 6,
            },
            OutboxTickSummaryJsonContext.Default.OutboxTickSummary
        );

        Assert.Equal("""{"claimed":2,"relayed":1,"deduplicated":1,"backlog":5,"quarantineTotal":3,"requeued":4,"discarded":6}""", stored);
    }

    [Fact]
    public void An_id_sample_lists_ten_ids_and_marks_the_rest()
    {
        Guid[] ids = [.. Enumerable.Range(0, 11).Select(_ => Guid.NewGuid())];
        var ten = string.Join(", ", ids.Take(10).Select(id => new JobRef(id)));

        Assert.Equal(ten, OutboxRelay.FormatSample(ids[..10]));
        Assert.Equal(ten + ", ...", OutboxRelay.FormatSample(ids));
        Assert.Equal("", OutboxRelay.FormatSample([]));
    }

    [Fact]
    public async Task Duplicate_handoffs_coalesce_to_the_earliest_representative_and_delete_the_group()
    {
        var early = Row("k1", id: Guid.NewGuid());
        var late = Row("k1", id: Guid.NewGuid());
        var store = new FakeStore(early, late);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        var batch = Assert.Single(target.Batches);
        var request = Assert.Single(batch);
        Assert.Equal("k1", request.IdempotencyKey);
        Assert.Equal([early.JobRef, late.JobRef], store.Deleted.ToHashSet());
        // Two rows claimed, one job inserted, one coalesced member absorbed as a dedup.
        Assert.Equal(new OutboxTickSummary(2, 1, 1, 0, 0), summary);
    }

    [Theory]
    [InlineData(EnqueueJobAction.Inserted, 1, 2)]
    [InlineData(EnqueueJobAction.Deduplicated, 0, 3)]
    public async Task Three_coalesced_rows_count_one_relayed_job_or_three_deduplicated_rows(
        EnqueueJobAction action,
        int relayed,
        int deduplicated
    )
    {
        // A newly inserted job relays once and absorbs the other two rows; a job the target already held absorbs all three.
        var store = new FakeStore(Row("k1"), Row("k1"), Row("k1"));
        var target = new FakeSubmission { Action = action };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Single(Assert.Single(target.Batches));
        Assert.Equal(3, store.Deleted.Count);
        Assert.Equal(new OutboxTickSummary(3, relayed, deduplicated, 0, 0), summary);
    }

    [Fact]
    public async Task Case_variant_namespaces_coalesce_while_case_variant_keys_stay_two_groups()
    {
        // The namespace is a name and folds at the target, so "Orders" and "orders" with one key are the same
        // handoff: ONE group, one target entry, both rows delete. The key is exact, so "ORD-1" beside "ord-1" is
        // a second job, never coalesced into the first.
        var upper = Row("ord-1", ns: "Orders", id: Guid.NewGuid());
        var lower = Row("ord-1", id: Guid.NewGuid());
        var otherKey = Row("ORD-1", id: Guid.NewGuid());
        var store = new FakeStore(upper, lower, otherKey);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        var batch = Assert.Single(target.Batches);
        Assert.Equal(2, batch.Count);
        Assert.Equal([upper.JobRef, lower.JobRef, otherKey.JobRef], store.Deleted.ToHashSet());
    }

    [Fact]
    public async Task Whitespace_variant_namespaces_and_idempotency_keys_coalesce_into_one_group()
    {
        // Non-.NET outbox writers may stage surrounding whitespace that EnqueueJobsHandler trims;
        // coalescing must trim too so duplicate trimmed keys never split into two groups and stall the batch.
        var canonical = Row("order-1", ns: "orders", id: Guid.NewGuid());
        var paddedKey = Row(" order-1 ", ns: "orders", id: Guid.NewGuid());
        var paddedNs = Row("order-1", ns: " Orders ", id: Guid.NewGuid());
        var store = new FakeStore(canonical, paddedKey, paddedNs);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        var batch = Assert.Single(target.Batches);
        Assert.Single(batch);
        Assert.Equal([canonical.JobRef, paddedKey.JobRef, paddedNs.JobRef], store.Deleted.ToHashSet());
        Assert.Equal(new OutboxTickSummary(3, 1, 2, 0, 0), summary);
    }

    [Fact]
    public async Task A_coalesced_member_naming_another_tenant_is_refused_as_it_would_be_alone()
    {
        // Apart, the enqueue refuses the second tenant's handoff, since the key belongs to the first tenant's job; claimed
        // in one tick it must not read as delivered into that job. A member with no tenant still matches.
        var first = Row("k1", tenant: "acme");
        var untenanted = Row("k1");
        var other = Row("k1", tenant: "globex");
        var store = new FakeStore(first, untenanted, other);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Single(Assert.Single(target.Batches));
        Assert.Equal([first.JobRef, untenanted.JobRef], store.Deleted.ToHashSet());
        var refused = Assert.Single(store.Rescheduled);
        Assert.Equal((other.JobRef, 1), (refused.JobRef, refused.FailureCount));
        Assert.Equal("Enqueue rejected: the idempotency key belongs to another tenant's job.", refused.LastError);
        Assert.Equal(new OutboxTickSummary(3, 1, 1, 0, 0), summary);
    }

    [Fact]
    public async Task Target_deduplication_is_a_safe_outcome_and_deletes_the_group()
    {
        var row = Row("k1");
        var store = new FakeStore(row);
        var target = new FakeSubmission { Action = EnqueueJobAction.Deduplicated };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Contains(row.JobRef, store.Deleted);
        Assert.Empty(store.Quarantined);
        // The target already held the handoff: nothing relayed, the whole group counts as deduplicated.
        Assert.Equal(new OutboxTickSummary(1, 0, 1, 0, 0), summary);
    }

    [Fact]
    public async Task A_deterministic_rejection_halves_the_batch_down_to_the_bad_group()
    {
        // Three distinct (namespace, idempotency key) groups; the last carries a bad route. The whole-batch attempt is
        // rejected, so the relay sends each half on its own: the first good group lands alone, the half of two is
        // rejected and halved again, and the bad group earns its own rejection. The two good groups ingest and
        // delete, and the bad group reschedules.
        var good1 = Row("good1", job: "process");
        var good2 = Row("good2", job: "process");
        var bad = Row("bad", job: "bad");
        var store = new FakeStore(good1, good2, bad);
        // Deterministic rejection whenever the batch contains the "bad" job.
        var target = new FakeSubmission { RejectWhen = reqs => reqs.Any(r => r.JobName == "bad") };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Contains(good1.JobRef, store.Deleted);
        Assert.Contains(good2.JobRef, store.Deleted);
        Assert.DoesNotContain(bad.JobRef, store.Deleted);
        // The halved retries count too: two groups relayed, the rejected group counts nothing.
        Assert.Equal(new OutboxTickSummary(3, 2, 0, 0, 0), summary);
        var reschedule = Assert.Single(store.Rescheduled);
        Assert.Equal(bad.JobRef, reschedule.JobRef);
        Assert.Equal(1, reschedule.FailureCount);
        Assert.True(reschedule.BackoffSeconds > 0, "backoff pushes the next attempt into the future");
        // The whole batch, good1 alone, the half of two, good2 alone, and the bad group alone.
        Assert.Equal(5, target.Calls);
    }

    [Fact]
    public async Task One_bad_group_in_a_full_batch_is_found_in_a_few_calls_while_the_rest_ingest_in_halves()
    {
        // 999 good groups and one bad route, staged last. Each halving sends the half without the bad group to the
        // target whole, so finding the bad group costs two calls per halving of the batch, not a call per group.
        ClaimOutboxRow[] good = [.. Enumerable.Range(0, 999).Select(i => Row($"k{i}"))];
        var bad = Row("bad", job: "bad");
        var store = new FakeStore([.. good, bad]);
        var target = new FakeSubmission { RejectWhen = reqs => reqs.Any(r => r.JobName == "bad") };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal(new OutboxTickSummary(1000, 999, 0, 0, 0), summary);
        Assert.Equal(999, store.Deleted.Count);
        Assert.Equal(bad.JobRef, Assert.Single(store.Rescheduled).JobRef);
        // The whole batch, then two calls for each of the ten halvings that still held the bad group.
        Assert.Equal(21, target.Calls);
    }

    [Fact]
    public async Task A_recoverable_rejection_at_the_threshold_quarantines_and_the_tick_answers_the_row()
    {
        var bad = Row("bad", job: "bad", failureCount: 4);
        var store = new FakeStore(bad);
        var target = new FakeSubmission { RejectWhen = _ => true };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, quarantined) = await svc.RunTickAsync(Options(threshold: 5), TestContext.Current.CancellationToken);

        Assert.Equal([bad.JobRef], quarantined);
        Assert.Equal(1, summary.Claimed);
        Assert.Contains(bad.JobRef, store.Quarantined);
        Assert.Empty(store.Rescheduled);
    }

    [Fact]
    public async Task A_malformed_meta_row_quarantines_immediately_without_calling_the_target()
    {
        var row = Row("k1", meta: "{ not json");
        var store = new FakeStore(row);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (_, quarantined) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal([row.JobRef], quarantined);
        Assert.Contains(row.JobRef, store.Quarantined);
        Assert.Empty(target.Batches);
    }

    [Fact]
    public async Task A_malformed_row_quarantines_alone_and_its_well_formed_key_mates_still_relay()
    {
        var malformed = Row("k1", meta: "{ not json");
        var member = Row("k1");
        var store = new FakeStore(malformed, member);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (_, quarantined) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal([malformed.JobRef], quarantined);
        Assert.Equal([malformed.JobRef], store.Quarantined);
        Assert.Equal([member.JobRef], store.Deleted);
        Assert.Single(target.Batches);
    }

    [Fact]
    public async Task A_malformed_row_with_no_tenant_never_stands_for_its_key_mates_tenants()
    {
        // The malformed row is quarantined and the next row stands for the key, so the third row is another tenant's.
        var malformed = Row("k1", meta: "{ not json");
        var first = Row("k1", tenant: "acme");
        var other = Row("k1", tenant: "globex");
        var store = new FakeStore(malformed, first, other);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal([malformed.JobRef], store.Quarantined);
        Assert.Equal([first.JobRef], store.Deleted);
        Assert.Equal(other.JobRef, Assert.Single(store.Rescheduled).JobRef);
    }

    [Fact]
    public async Task A_payload_past_the_targets_cap_quarantines_its_row_and_one_at_the_cap_delivers()
    {
        // A JSON string of exactly the byte length asked for.
        static byte[] Payload(int bytes) => System.Text.Encoding.UTF8.GetBytes('"' + new string('x', bytes - 2) + '"');
        var cap = Options().MaxInlinePayloadBytes;
        var over = Row("k1", data: Payload(cap + 1));
        var atCap = Row("k2", data: Payload(cap));
        var store = new FakeStore(over, atCap);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        // The target would refuse it on every try, so the row spends no retries on the way to quarantine.
        Assert.Equal([over.JobRef], store.Quarantined);
        Assert.Equal([atCap.JobRef], store.Deleted);
        Assert.Empty(store.Rescheduled);
    }

    [Fact]
    public async Task A_null_tag_entry_quarantines_its_row_while_its_batch_mates_deliver_in_the_same_tick()
    {
        var poison = Row("k1", meta: """{"tags":[null]}""");
        var good = Row("k2");
        var store = new FakeStore(poison, good);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal([poison.JobRef], store.Quarantined);
        Assert.Equal([good.JobRef], store.Deleted);
        Assert.Empty(store.Released);
    }

    [Fact]
    public async Task A_tick_drains_in_thousand_row_batches_until_a_claim_comes_back_short()
    {
        var store = new FakeStore([.. Enumerable.Range(0, 2500).Select(i => Row($"k{i}"))]);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal(3, store.ClaimCalls);
        Assert.Equal(2500, store.Deleted.Count);
        Assert.Equal(new OutboxTickSummary(2500, 2500, 0, 0, 0), summary);
    }

    [Fact]
    public async Task A_spent_time_budget_ends_the_tick_after_the_batch_in_flight()
    {
        var store = new FakeStore([.. Enumerable.Range(0, 2500).Select(i => Row($"k{i}"))]);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store.Source(), target.Jobs()) { TimeBudget = TimeSpan.Zero };

        var (summary, _) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal(1, store.ClaimCalls);
        // The summary reports the one batch relayed and the rest as the backlog the next tick continues.
        Assert.Equal(new OutboxTickSummary(1000, 1000, 0, 1500, 0), summary);
    }

    [Fact]
    public async Task A_group_rejection_increments_each_rows_own_count_and_only_over_threshold_rows_quarantine()
    {
        // One (namespace, idempotency key) group with two staged duplicates at different failure counts: 0 and 4.
        var fresh = Row("k1", failureCount: 0, id: Guid.NewGuid());
        var aged = Row("k1", failureCount: 4, id: Guid.NewGuid());
        var store = new FakeStore(fresh, aged);
        var target = new FakeSubmission { RejectWhen = _ => true };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        // The count-4 row reaches the threshold of five and quarantines; the count-0 row reschedules at 1.
        await svc.RunTickAsync(Options(threshold: 5), TestContext.Current.CancellationToken);

        Assert.Equal([aged.JobRef], store.Quarantined);
        var resched = Assert.Single(store.Rescheduled);
        Assert.Equal(fresh.JobRef, resched.JobRef);
        Assert.Equal(1, resched.FailureCount);
    }

    [Fact]
    public async Task Budget_exhaustion_releases_the_unprocessed_remainder_and_ends_the_tick()
    {
        // Every batch fully rejects, so each 1,000-group claim is halved down to its single groups, about two target
        // calls per group. The shared per-tick target-enqueue budget caps the total at MaxTargetEnqueues: when it
        // runs out mid-batch the unresolved remainder is RELEASED (not rescheduled), which only happens under budget
        // exhaustion, and the tick then ends.
        var rows = Enumerable.Range(0, 6000).Select(i => Row($"k{i}", job: "bad")).ToArray();
        var store = new FakeStore(rows);
        var target = new FakeSubmission { RejectWhen = _ => true };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        // A high threshold so the rejections reschedule rather than quarantine (no tick failure).
        await svc.RunTickAsync(Options(threshold: 1000), TestContext.Current.CancellationToken);

        // The budget bounds total target enqueues; a run with unlimited budget would reschedule every row
        // and release none, so a non-empty release set is the signature of mid-batch budget exhaustion.
        Assert.NotEmpty(store.Released);
        Assert.True(store.Rescheduled.Count < rows.Length, "the released remainder was not rescheduled");
        Assert.Empty(store.Deleted);
    }

    [Fact]
    public async Task Cancellation_releases_the_claimed_batch_best_effort()
    {
        var row = Row("k1");
        var store = new FakeStore(row);
        using var cts = new CancellationTokenSource();
        var target = new FakeSubmission
        {
            OnEnqueue = () =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            },
        };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        await Assert.ThrowsAsync<OperationCanceledException>(() => svc.RunTickAsync(Options(), cts.Token));

        Assert.Contains(row.JobRef, store.Released);
        Assert.Empty(store.Deleted);
    }

    [Fact]
    public async Task A_representative_whose_ref_another_job_holds_quarantines_alone_and_its_members_wait()
    {
        // A keyed group goes to the target under its earliest row's ref. When another job holds that ref the row is a
        // contract error and quarantines alone, and the rest of its group is released for a later tick to send.
        var representative = Row("k1", id: Guid.NewGuid());
        var member = Row("k1", id: Guid.NewGuid());
        var store = new FakeStore(representative, member);
        var target = new FakeSubmission
        {
            OnEnqueue = () => throw new InvalidOperationException("the ref is taken"),
            Held = [new ListJobsByRefItem(representative.JobRef, "orders", "another-job", 1, null)],
        };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var (_, quarantined) = await svc.RunTickAsync(Options(), TestContext.Current.CancellationToken);

        Assert.Equal([representative.JobRef], quarantined);
        Assert.Equal([representative.JobRef], store.Quarantined);
        Assert.Equal([member.JobRef], store.Released);
        Assert.Empty(store.Deleted);
        Assert.Equal(1, target.Calls);
    }

    [Fact]
    public async Task A_read_that_fails_after_a_target_fault_reports_the_target_fault_with_its_stack()
    {
        var store = new FakeStore(Row("k1"));
        var target = new FakeSubmission
        {
            OnEnqueue = () => throw new InvalidOperationException("target unavailable"),
            HeldReadFails = () => new TimeoutException("ledger read timed out"),
        };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RunTickAsync(Options(), TestContext.Current.CancellationToken)
        );

        Assert.Equal("target unavailable", thrown.Message);
        Assert.Contains($"{nameof(FakeSubmission)}.Answer", thrown.StackTrace, StringComparison.Ordinal);
        Assert.Empty(store.Deleted);
    }

    [Fact]
    public async Task A_read_that_fails_after_a_rejection_reports_the_read()
    {
        // A rejection is an answer, not a fault, so the failed read is the tick's only failure.
        var store = new FakeStore(Row("k1"));
        var target = new FakeSubmission
        {
            RejectWhen = static _ => true,
            HeldReadFails = () => new TimeoutException("ledger read timed out"),
        };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        await Assert.ThrowsAsync<TimeoutException>(() => svc.RunTickAsync(Options(), TestContext.Current.CancellationToken));

        Assert.Empty(store.Deleted);
        Assert.Empty(store.Rescheduled);
    }

    [Fact]
    public async Task A_transient_target_failure_is_infrastructure_releases_the_claim_and_fails_the_tick()
    {
        var row = Row("k1");
        var store = new FakeStore(row);
        // A plain transient exception (not OCE, ArgumentException, or PayloadTooLargeException) is
        // classified as infrastructure: the claim is released best-effort and the tick fails without
        // consuming any quarantine budget.
        var target = new FakeSubmission { OnEnqueue = () => throw new InvalidOperationException("target unavailable") };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RunTickAsync(Options(), TestContext.Current.CancellationToken));

        Assert.Contains(row.JobRef, store.Released);
        Assert.Empty(store.Quarantined);
        Assert.Empty(store.Deleted);
    }

    [Fact]
    public async Task A_target_fault_on_a_half_of_a_rejected_batch_fails_the_tick_with_that_fault()
    {
        // The whole batch is rejected for its bad group, and the target then fails on the first half: the fault is
        // the tick's, where a half that answered nothing would leave its rows claimed and undecided.
        var store = new FakeStore(Row("good", job: "process"), Row("bad", job: "bad"));
        var calls = 0;
        var target = new FakeSubmission
        {
            OnEnqueue = () =>
            {
                if (++calls == 2)
                {
                    throw new InvalidOperationException("target unavailable");
                }
            },
            RejectWhen = reqs => reqs.Any(r => r.JobName == "bad"),
        };
        var svc = new OutboxRelay(store.Source(), target.Jobs());

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RunTickAsync(Options(), TestContext.Current.CancellationToken)
        );

        Assert.Equal("target unavailable", thrown.Message);
        Assert.Equal(2, target.Calls);
        Assert.Empty(store.Deleted);
        Assert.Empty(store.Rescheduled);
    }

    [Fact]
    public async Task A_transient_store_failure_surfaces_as_an_infrastructure_tick_failure()
    {
        // A plain transient exception surfacing through the store (a source-database fault) fails the
        // tick and is retried on the next tick; it never quarantines a row.
        var store = Source(call => call.Stem == "ClaimOutbox" ? throw new InvalidOperationException("source database unavailable") : null);
        var target = new FakeSubmission();
        var svc = new OutboxRelay(store, target.Jobs());

        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.RunTickAsync(Options(), TestContext.Current.CancellationToken));

        Assert.Empty(target.Batches);
    }

    /// <summary>
    /// The real owned batch enqueue over a scripted session: each enqueue round trip is recorded as the rows it
    /// bound, rejected when the script says so, and otherwise answered with one outcome per row.
    /// </summary>
    private sealed class FakeSubmission
    {
        public EnqueueJobAction Action { get; init; } = EnqueueJobAction.Inserted;
        public Func<IReadOnlyList<Enqueued>, bool>? RejectWhen { get; init; }
        public Action? OnEnqueue { get; init; }

        /// <summary>The jobs the ledger holds under the refs a failed enqueue sent; none unless a test names them.</summary>
        public IReadOnlyList<ListJobsByRefItem> Held { get; init; } = [];

        /// <summary>When set, the read of held refs throws what it makes instead of answering.</summary>
        public Func<Exception>? HeldReadFails { get; init; }

        public List<IReadOnlyList<Enqueued>> Batches { get; } = [];
        public int Calls { get; private set; }

        public JobsOperations Jobs() => new ScriptedSession(Answer).Services().GetRequiredService<JobsOperations>();

        // Each enqueue routine answers its own row: one for a single request, one per ordinal for a batch.
        private object Answer(BoundCall call)
        {
            if (call.Stem == "ListJobsByRef")
            {
                return HeldReadFails is { } fail ? throw fail() : Held.ToArray();
            }

            Calls++;
            OnEnqueue?.Invoke();
            var requests = Requests(call);
            if (RejectWhen?.Invoke(requests) == true)
            {
                throw new ArgumentException("deterministic target rejection");
            }
            Batches.Add(requests);
            return call.Stem == "EnqueueJob"
                ? new[] { new EnqueueJobRow(0, 1, JobRef.New(), Action) }
                : requests.Select((_, ordinal) => new EnqueueJobsRow(ordinal, 1, JobRef.New(), Action)).ToArray();
        }

        // One row binds its columns; a batch binds its rows as one JSON array.
        private static List<Enqueued> Requests(BoundCall call)
        {
            if (call.Stem == "EnqueueJob")
            {
                return [new Enqueued((string)call.Parameters["p_job_name"]!, call.Parameters["p_idempotency_key"] as string)];
            }

            using var document = JsonDocument.Parse((string)call.Parameters["p_rows"]!);
            return
            [
                .. document
                    .RootElement.EnumerateArray()
                    .Select(row => new Enqueued(row.GetProperty("job_name").GetString()!, row.GetProperty("idempotency_key").GetString())),
            ];
        }
    }

    /// <summary>One enqueued row as the target bound it.</summary>
    private sealed record Enqueued(string JobName, string? IdempotencyKey);

    [Fact(DisplayName = "A command over more rows than one statement moves is applied in batches and reported whole")]
    public async Task A_large_signal_plan_is_applied_in_batches()
    {
        var planned = Enumerable.Range(0, OutboxSignalApplier.ApplyBatch + 1).Select(_ => Guid.NewGuid()).ToList();
        var batches = new List<Guid[]>();
        var source = Source(call =>
            call.Stem switch
            {
                "ListQuarantinedOutboxIds" => planned.Select(id => new ListQuarantinedOutboxIdsRow(id)).ToList(),
                "RequeueQuarantinedOutbox" => Requeue(call),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        var stored = JsonSerializer.SerializeToUtf8Bytes(
            new OutboxSignalPayload(Guid.NewGuid(), "ops", null, JobRefs: null),
            OutboxSignalJsonContext.Default.OutboxSignalPayload
        );
        using var ledger = new ScriptedSession(call =>
            call.Stem switch
            {
                "GetOutboxSignal" => call.Get(ActaSchema.Checkpoint.CheckpointName) == OutboxSignalNames.Requeue
                    ? new CheckpointValue(JobPayloadFormat.Json.Id, stored, 1)
                    : null,
                "PlanOutboxSignal" => new PlanOutboxSignalRow(1),
                "ConsumeOutboxSignal" => new ConsumeOutboxSignalRow(1),
                _ => throw new NotSupportedException(call.Stem),
            }
        ).Services();

        var (requeued, discarded) = await new OutboxSignalApplier(source, ledger.GetRequiredService<OutboxOperations>()).ApplyAsync(
            slotJobId: 1,
            TestContext.Current.CancellationToken
        );

        Assert.Equal((planned.Count, 0), (requeued, discarded));
        Assert.Equal([OutboxSignalApplier.ApplyBatch, 1], batches.Select(batch => batch.Length));
        Assert.Equal(planned, batches.SelectMany(batch => batch));

        List<RequeueQuarantinedOutboxRow> Requeue(BoundCall call)
        {
            var ids = JsonSerializer.Deserialize<Guid[]>(call.Get(OutboxSchema.Sql.JobRefsOptional)!)!;
            batches.Add(ids);
            return [.. ids.Select(id => new RequeueQuarantinedOutboxRow(id))];
        }
    }

    // The real outbox source over a scripted session, binding through the SQLite source dialect.
    private static OutboxOperations.Source Source(Func<BoundCall, object?> answer) =>
        OutboxOperations.OpenSource(new ScriptedSession(answer) { Dialect = new SqliteOutboxDialect() });

    /// <summary>
    /// The due rows in memory behind the real source: a claim takes up to the bound batch size in staging
    /// order, and each finalize records the ids or the per-row records it bound.
    /// </summary>
    private sealed class FakeStore(params ClaimOutboxRow[] rows)
    {
        private readonly Queue<ClaimOutboxRow> _due = new(rows);

        public int ClaimCalls { get; private set; }
        public List<Guid> Deleted { get; } = [];
        public List<OutboxReschedule> Rescheduled { get; } = [];
        public List<Guid> Quarantined { get; } = [];
        public List<Guid> Released { get; } = [];

        public OutboxOperations.Source Source() =>
            OutboxRelayTests.Source(call =>
                call.Stem switch
                {
                    "ClaimOutbox" => Claim(call.Get(OutboxSchema.Sql.ClaimBatchSize)),
                    "RemoveClaimedOutbox" => Record(Deleted, Ids(call)),
                    "ReleaseClaimedOutbox" => Record(Released, Ids(call)),
                    "RescheduleOutbox" => Record(Rescheduled, Records(call, Reschedule)),
                    "QuarantineOutbox" => Record(Quarantined, Records(call, static r => r.GetProperty("job_ref").GetGuid())),
                    // The unclaimed remainder plus everything released back stands in for the Pending backlog.
                    "CountOutboxBacklog" => (long)(_due.Count + Released.Count),
                    "CountQuarantinedOutbox" => (long)Quarantined.Count,
                    _ => throw new NotSupportedException(call.Stem),
                }
            );

        private ClaimOutboxRow[] Claim(int batchSize)
        {
            ClaimCalls++;
            var batch = new List<ClaimOutboxRow>();
            while (batch.Count < batchSize && _due.Count > 0)
            {
                batch.Add(_due.Dequeue());
            }
            return [.. batch];
        }

        private static object? Record<T>(List<T> into, IEnumerable<T> items)
        {
            into.AddRange(items);
            return null;
        }

        // A finalize binds its rows as JSON: an array of ids, or one record per row.
        private static List<Guid> Ids(BoundCall call) => Json(call.Get(OutboxSchema.Sql.JobRefs), static e => e.GetGuid());

        private static List<T> Records<T>(BoundCall call, Func<JsonElement, T> read) => Json(call.Get(OutboxSchema.Sql.RowRecords), read);

        private static OutboxReschedule Reschedule(JsonElement row) =>
            new(
                row.GetProperty("job_ref").GetGuid(),
                row.GetProperty("failure_count").GetInt32(),
                row.GetProperty("backoff_seconds").GetInt32(),
                row.GetProperty("failure_message").GetString()!
            );

        private static List<T> Json<T>(string json, Func<JsonElement, T> read)
        {
            using var document = JsonDocument.Parse(json);
            return [.. document.RootElement.EnumerateArray().Select(read)];
        }
    }
}
