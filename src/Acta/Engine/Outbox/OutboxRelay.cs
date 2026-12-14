using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Acta;

/// <summary>
/// Provider-neutral relay policy for one <c>sys.outbox</c> tick: claim due source rows in bounded
/// batches, coalesce duplicate handoffs, enqueue representatives through the owned batch path, then
/// finalize under the claim token. Retry, per-group rejection isolation, quarantine, and the
/// bounded tick summary all live here; the source is the injected <see cref="OutboxOperations.Source"/> and the target is
/// the owned batch enqueue, <see cref="IJobs.EnqueueJobsAsync(IReadOnlyList{EnqueueJobRequest}, CancellationToken)"/>.
/// </summary>
internal sealed class OutboxRelay(
    OutboxOperations.Source source,
    JobsOperations jobs,
    ILogger<OutboxRelay>? log = null,
    IJobPayloadSerializerRegistry? serializers = null
)
{
    /// <summary>
    /// Per tick: source claims of BatchSize rows, the batch enqueue's limit, until a claim comes back short or the soft
    /// <see cref="TimeBudget"/> is spent; the next tick continues any backlog. The budget is checked between batches, so
    /// the batch in flight always finishes.
    /// </summary>
    private const int BatchSize = 1000;

    /// <summary>
    /// The soft bound on one tick's drain, well inside the 300s execution timeout <c>sys.outbox</c> inherits. Internal
    /// and init-only so a spec can end a tick after one batch without staging a timed backlog; production never sets it.
    /// </summary>
    internal TimeSpan TimeBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The bound source, exposed so operator surfaces resolve reads (quarantine listing) against the same
    /// source the tick drains - the registry's 1:1 namespace-to-source invariant is what makes this the
    /// right source for the slot's parked commands.
    /// </summary>
    internal OutboxOperations.Source Source => source;

    /// <summary>
    /// One shared per-tick work budget, measured in target-enqueue attempts. Source claims (each at least one
    /// attempt) and the halved retries of a rejected batch both draw it down, so isolating a rejected batch is work
    /// inside the tick bound rather than a way past it. A non-rejecting batch spends one attempt, so only the time budget
    /// bounds the happy path, while an all-rejecting workload spends about two attempts per group and releases its
    /// unprocessed remainder once the attempts run out instead of retrying past the 180s source lease.
    /// </summary>
    private const int MaxTargetEnqueues = 5120;

    /// <summary>
    /// Deliberately shorter than Backoff.Default. A job's retry horizon is sized for a human to
    /// read the alert; a stuck outbox row is undelivered product, so once the target recovers the
    /// relay should not sit on a day-long delay before noticing.
    /// </summary>
    private static readonly Backoff RowBackoff = Backoff.Exponential(TimeSpan.FromMinutes(1), TimeSpan.FromHours(8));

    /// <summary>The enqueue's own refusal of a key another tenant's job holds, which a row that arrives alone records.</summary>
    private const string TenantMismatchMessage = "Enqueue rejected: the idempotency key belongs to another tenant's job.";

    private readonly ILogger _log = log ?? NullLogger<OutboxRelay>.Instance;
    private readonly int _maxJsonDepth = JobPayload.MaxJsonDepth(serializers);

    private sealed class OutboxGroup
    {
        public readonly ClaimOutboxRow Representative;
        public readonly IReadOnlyList<ClaimOutboxRow> Rows;

        public OutboxGroup(ClaimOutboxRow Representative, IReadOnlyList<ClaimOutboxRow> Rows)
        {
            this.Representative = Representative;
            this.Rows = Rows;
            Ids = Rows.Select(r => r.JobRef).ToList();
        }

        /// <summary>Materialized once at construction (read on both the finalize and release paths).</summary>
        public IReadOnlyList<Guid> Ids { get; }
    }

    /// <summary>
    /// The one verdict a claimed group's pass reaches, which alone decides its source finalization and its accounting.
    /// Error is the message of a rejection or a reconstruction failure.
    /// </summary>
    private readonly struct GroupVerdict
    {
        public readonly OutboxGroup Group;
        public readonly GroupVerdictKind Kind;
        public readonly string? Error;

        public GroupVerdict(OutboxGroup Group, GroupVerdictKind Kind, string? Error = null)
        {
            this.Group = Group;
            this.Kind = Kind;
            this.Error = Error;
        }
    }

    private enum GroupVerdictKind
    {
        Inserted,
        Deduplicated,
        Rejected,
        Malformed,
        Deferred,
    }

    /// <summary>
    /// Mutable per-tick target-enqueue allowance shared across every batch and its halved retries.
    /// </summary>
    private sealed class TickBudget(int remaining)
    {
        public int Remaining { get; private set; } = remaining;

        public bool TryConsume()
        {
            if (Remaining <= 0)
            {
                return false;
            }

            Remaining--;
            return true;
        }
    }

    /// <summary>
    /// Runs one relay tick and answers its accounting and the rows it quarantined. Infrastructure failures fail the
    /// tick (so the system-job alert path fires); recoverable row rejections below the threshold reschedule quietly.
    /// </summary>
    public async Task<(OutboxTickSummary Summary, IReadOnlyList<Guid> Quarantined)> RunTickAsync(
        OutboxRelayTickOptions options,
        CancellationToken ct
    )
    {
        // No pre-flight shape check: the table comes from the tested DDL API, so an incompatible table
        // surfaces as a claim/finalize SQL error, an infrastructure failure that fails only this tick.
        var token = Guid.NewGuid();
        var quarantinedIds = new List<Guid>();
        var budget = new TickBudget(MaxTargetEnqueues);
        var claimedTotal = 0;
        var relayed = 0;
        var deduplicated = 0;
        var elapsed = Stopwatch.StartNew();

        while (budget.Remaining > 0)
        {
            var claimed = (await source.ClaimAsync(new ClaimOutboxCommand(token, BatchSize, options.LeaseTtlSeconds), ct)).Rows;
            if (claimed.Count == 0)
            {
                break;
            }

            claimedTotal += claimed.Count;
            bool deferred;
            try
            {
                var batch = await ProcessBatchAsync(claimed, token, options, budget, ct);
                relayed += batch.Relayed;
                deduplicated += batch.Deduplicated;
                quarantinedIds.AddRange(batch.Quarantined);
                deferred = batch.Deferred;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await ReleaseBestEffortAsync(token, claimed.Select(r => r.JobRef).ToList());
                throw;
            }

            // A short batch means the backlog is drained, except that a claim takes one row per lane: the row
            // behind a delivered lane head became claimable only now.
            if (deferred || (claimed.Count < BatchSize && !claimed.Any(static r => r.Lane is not null)))
            {
                break;
            }

            if (elapsed.Elapsed >= TimeBudget)
            {
                break;
            }
        }

        if (quarantinedIds.Count > 0 && _log.IsEnabled(LogLevel.Error))
        {
            ActaLog.OutboxRowsQuarantined(
                _log,
                $"{quarantinedIds.Count} row(s), source '{options.SourceName}', ids [{FormatSample(quarantinedIds)}]"
            );
        }

        // Both totals are read after finalization, so the summary reports what still awaits relay and
        // what currently sits in quarantine - the cross-peer channel operator surfaces read.
        var backlog = await source.CountBacklogAsync(ct);
        var quarantineTotal = await source.CountQuarantinedAsync(ct);
        return (new OutboxTickSummary(claimedTotal, relayed, deduplicated, backlog, quarantineTotal), quarantinedIds);
    }

    /// <summary>The bounded 10-id sample the quarantine alert, its log line, and an operator command's evidence share,
    /// so none prints the full (up to 5,120) id set.</summary>
    internal static string FormatSample(IReadOnlyList<Guid> ids)
    {
        var sample = string.Join(", ", ids.Take(10).Select(static id => new JobRef(id)));
        var suffix = ids.Count > 10 ? ", ..." : "";
        return $"{sample}{suffix}";
    }

    /// <summary>
    /// Processes one claimed batch and finalizes each group by its verdict, answering the batch's accounting and the
    /// rows it quarantined. Deferred is true when the per-tick target-enqueue budget ran out mid-batch: the deferred
    /// groups were released and the tick must end.
    /// </summary>
    private async Task<(int Relayed, int Deduplicated, List<Guid> Quarantined, bool Deferred)> ProcessBatchAsync(
        IReadOnlyList<ClaimOutboxRow> claimed,
        Guid token,
        OutboxRelayTickOptions options,
        TickBudget budget,
        CancellationToken ct
    )
    {
        var verdicts = new List<GroupVerdict>();
        var valid = new List<(EnqueueJobRequest Request, OutboxGroup Group)>();
        foreach (var coalesced in Coalesce(claimed))
        {
            // The next row stands in for a malformed representative, so a malformed row is quarantined alone.
            var rows = coalesced.Rows;
            while (rows.Count > 0)
            {
                var representative = rows[0];
                EnqueueJobRequest request;
                try
                {
                    request = OutboxRequestReconstruction.ToRequest(representative, options.MaxInlinePayloadBytes, _maxJsonDepth);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Reconstruction does no I/O, so any throw is deterministic for this row: quarantine the row
                    // instead of failing the batch, which the claim order would hand back every tick.
                    verdicts.Add(
                        new GroupVerdict(new OutboxGroup(representative, [representative]), GroupVerdictKind.Malformed, ex.Message)
                    );
                    rows = [.. rows.Skip(1)];
                    continue;
                }

                // Tenants are compared with the row whose job the members join, never with one quarantined above.
                var (group, mismatched) = SplitTenantMismatches(new OutboxGroup(representative, rows));
                if (mismatched is not null)
                {
                    verdicts.Add(new GroupVerdict(mismatched, GroupVerdictKind.Rejected, TenantMismatchMessage));
                }
                valid.Add((request, group));
                break;
            }
        }

        try
        {
            verdicts.AddRange(await EnqueueGroupsAsync(valid, budget, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Infrastructure/target-availability failure: release the claimed batch best-effort and fail
            // the tick without consuming any row's quarantine budget. Partially-enqueued rows are safe;
            // the next tick finds them delivered, by their key or by their ref.
            await ReleaseBestEffortAsync(token, claimed.Select(r => r.JobRef).ToList());
            ActaLog.OutboxTargetEnqueueFailed(_log, ex, options.SourceName);
            throw;
        }

        var relayed = 0;
        var deduplicated = 0;
        var safeIds = new List<Guid>();
        var quarantines = new List<OutboxQuarantine>();
        var reschedules = new List<OutboxReschedule>();
        var deferredIds = new List<Guid>();
        foreach (var verdict in verdicts)
        {
            var group = verdict.Group;
            var error = verdict.Error;
            switch (verdict.Kind)
            {
                case GroupVerdictKind.Inserted:
                    // The representative relayed one new job and its coalesced members were absorbed.
                    relayed++;
                    deduplicated += group.Rows.Count - 1;
                    safeIds.AddRange(group.Ids);
                    break;
                case GroupVerdictKind.Deduplicated:
                    deduplicated += group.Rows.Count;
                    safeIds.AddRange(group.Ids);
                    break;
                case GroupVerdictKind.Malformed:
                    // A reconstruction failure is a pre-target contract failure: quarantine at once, leaving each row's
                    // existing failure count untouched (no retry budget was consumed).
                    quarantines.AddRange(group.Rows.Select(r => new OutboxQuarantine(r.JobRef, r.FailureCount, error!)));
                    break;
                case GroupVerdictKind.Rejected:
                    // Retry/quarantine state is row-specific and monotonic: each claimed row of the group advances
                    // its OWN failure count, so a group can partially quarantine (over-threshold rows quarantine,
                    // under-threshold rows reschedule) rather than inheriting one representative's count.
                    var groupQuarantined = 0;
                    foreach (var row in group.Rows)
                    {
                        var failureCount = row.FailureCount + 1;
                        if (failureCount >= options.QuarantineThreshold)
                        {
                            quarantines.Add(new OutboxQuarantine(row.JobRef, failureCount, error!));
                            groupQuarantined++;
                        }
                        else
                        {
                            var backoffSeconds = BackoffSchedule.ComputeDelaySeconds(failureCount, RowBackoff);
                            reschedules.Add(new OutboxReschedule(row.JobRef, failureCount, backoffSeconds, error!));
                        }
                    }

                    if (_log.IsEnabled(LogLevel.Information))
                    {
                        var detail =
                            $"{groupQuarantined} row(s) quarantined, {group.Rows.Count - groupQuarantined} rescheduled, "
                            + $"source '{options.SourceName}', job ref '{new JobRef(group.Representative.JobRef)}'";
                        ActaLog.OutboxRowGroupRejected(_log, group.Representative.JobNamespace, detail);
                    }
                    break;
                case GroupVerdictKind.Deferred:
                    deferredIds.AddRange(group.Ids);
                    break;
            }
        }

        // Finalization is one store round trip per outcome kind for the whole batch, not one per group.
        if (safeIds.Count > 0)
        {
            await source.RemoveClaimedAsync(new RemoveClaimedOutboxCommand(token, safeIds), ct);
        }

        if (quarantines.Count > 0)
        {
            await source.QuarantineAsync(new QuarantineOutboxCommand(token, quarantines), ct);
        }

        if (reschedules.Count > 0)
        {
            await source.RescheduleAsync(new RescheduleOutboxCommand(token, reschedules), ct);
        }

        // A group whose target enqueue never ran is released so the next tick continues the backlog, and this tick ends.
        if (deferredIds.Count > 0)
        {
            await ReleaseBestEffortAsync(token, deferredIds);
        }

        return (relayed, deduplicated, [.. quarantines.Select(static q => q.JobRef)], deferredIds.Count > 0);
    }

    /// <summary>
    /// The whole batch goes to the target in one round trip. The first failure of a batch is read against the ledger: a
    /// group whose ref a job holds is settled, and the rest go to the target once more. Otherwise a deterministic batch
    /// rejection is halved, and each half goes to the target on its own, down to the single group that earns the
    /// rejection: the offending group is isolated in a number of calls that grows with the logarithm of the batch, and
    /// every half without one ingests whole. An infrastructure fault propagates. Every attempt draws down the shared tick
    /// budget, and once it is spent every remaining group is Deferred. Answers one verdict per group.
    /// </summary>
    private async Task<List<GroupVerdict>> EnqueueGroupsAsync(
        IReadOnlyList<(EnqueueJobRequest Request, OutboxGroup Group)> groups,
        TickBudget budget,
        CancellationToken ct,
        bool settleHeld = true
    )
    {
        if (groups.Count == 0)
        {
            return [];
        }

        var verdicts = new List<GroupVerdict>();
        Exception? fault = null;
        try
        {
            verdicts = await TryEnqueueAsync(groups, budget, ct);
            if (verdicts[0].Kind != GroupVerdictKind.Rejected)
            {
                return verdicts;
            }
        }
        catch (Exception ex) when (settleHeld && !ct.IsCancellationRequested)
        {
            fault = ex;
        }

        if (settleHeld)
        {
            // A record the relay enqueued and then stopped before removing fails the batch on its held ref, whatever the
            // provider calls the error, so any failure pays for this read and a delivered batch never does.
            List<GroupVerdict> settled;
            List<(EnqueueJobRequest Request, OutboxGroup Group)> remaining;
            try
            {
                (settled, remaining) = await SettleHeldRefsAsync(groups, ct);
            }
            catch (Exception) when (fault is not null && !ct.IsCancellationRequested)
            {
                // The target's fault failed the batch, so a read that fails after it reports that fault, not its own.
                ExceptionDispatchInfo.Throw(fault);
                throw;
            }

            if (settled.Count > 0)
            {
                return [.. settled, .. await EnqueueGroupsAsync(remaining, budget, ct, settleHeld: false)];
            }

            if (fault is not null)
            {
                ExceptionDispatchInfo.Throw(fault);
            }
        }

        // A single group cannot be isolated further: a rejection of it is its own.
        if (groups.Count == 1)
        {
            return verdicts;
        }

        // Each half goes on its own, and one with no offending group lands in a single call.
        var half = groups.Count / 2;
        return
        [
            .. await EnqueueGroupsAsync([.. groups.Take(half)], budget, ct, settleHeld: false),
            .. await EnqueueGroupsAsync([.. groups.Skip(half)], budget, ct, settleHeld: false),
        ];
    }

    /// <summary>
    /// Reads which representatives' refs the ledger holds. A ref held by a job of the record's own namespace and name was
    /// delivered before and is settled as deduplicated. A ref another job holds quarantines its record, a contract error,
    /// and the record's coalesced members wait for the next tick. Answers the settled verdicts and the groups to send again.
    /// </summary>
    private async Task<(List<GroupVerdict> Settled, List<(EnqueueJobRequest Request, OutboxGroup Group)> Remaining)> SettleHeldRefsAsync(
        IReadOnlyList<(EnqueueJobRequest Request, OutboxGroup Group)> groups,
        CancellationToken ct
    )
    {
        var held = (await jobs.ListJobsByRefAsync([.. groups.Select(static g => g.Group.Representative.JobRef)], ct)).Jobs.ToDictionary(
            static job => job.JobRef
        );
        var settled = new List<GroupVerdict>();
        var remaining = new List<(EnqueueJobRequest Request, OutboxGroup Group)>();
        foreach (var (request, group) in groups)
        {
            var record = group.Representative;
            if (!held.TryGetValue(record.JobRef, out var job))
            {
                remaining.Add((request, group));
            }
            else if (IsNamed(job.JobNamespace, request.JobNamespace) && IsNamed(job.JobName, request.JobName))
            {
                settled.Add(new GroupVerdict(group, GroupVerdictKind.Deduplicated));
            }
            else
            {
                var error =
                    $"Its job_ref {new JobRef(record.JobRef)} already names a job of {job.JobNamespace}/{job.JobName}, "
                    + $"not of {request.JobNamespace}/{request.JobName}.";
                settled.Add(new GroupVerdict(new OutboxGroup(record, [record]), GroupVerdictKind.Malformed, error));
                if (group.Rows.Count > 1)
                {
                    settled.Add(new GroupVerdict(new OutboxGroup(group.Rows[1], [.. group.Rows.Skip(1)]), GroupVerdictKind.Deferred));
                }
            }
        }
        return (settled, remaining);
    }

    /// <summary>Whether a stored name is the name a record gives, which the enqueue trims and lowercases.</summary>
    private static bool IsNamed(string stored, string given) => string.Equals(stored, given.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One target round trip drawing a single unit of the shared budget, answering one verdict per group: all Deferred
    /// when the budget is spent and no call was made, Inserted or Deduplicated per group on safe ingestion, and all
    /// Rejected with the message on a deterministic rejection. Infrastructure faults throw.
    /// </summary>
    private async Task<List<GroupVerdict>> TryEnqueueAsync(
        IReadOnlyList<(EnqueueJobRequest Request, OutboxGroup Group)> groups,
        TickBudget budget,
        CancellationToken ct
    )
    {
        if (!budget.TryConsume())
        {
            return [.. groups.Select(static g => new GroupVerdict(g.Group, GroupVerdictKind.Deferred))];
        }

        try
        {
            // Each job takes its record's ref, and outcomes align with request order.
            var requests = groups.Select(static g => g.Request).ToList();
            var outcomes = (await jobs.EnqueueJobsAsync(requests, [.. groups.Select(static g => g.Group.Representative.JobRef)], ct)).Jobs;
            var verdicts = new List<GroupVerdict>(groups.Count);
            for (var index = 0; index < groups.Count; index++)
            {
                var inserted = outcomes[index].Action == EnqueueJobAction.Inserted;
                verdicts.Add(new GroupVerdict(groups[index].Group, inserted ? GroupVerdictKind.Inserted : GroupVerdictKind.Deduplicated));
            }
            return verdicts;
        }
        catch (Exception ex) when (IsDeterministicRejection(ex))
        {
            return [.. groups.Select(g => new GroupVerdict(g.Group, GroupVerdictKind.Rejected, ex.Message))];
        }
    }

    /// <summary>
    /// Group claimed rows by target identity; the earliest staged row is the representative sent to the
    /// target, avoiding the ledger's same-batch duplicate-key rejection. Groups keep the claim order.
    /// The group keeps every member row so retry/quarantine can advance each row's own failure
    /// count. The grouping key matches the target's dedup: the namespace folded like every name, the
    /// idempotency key exact, so two handoffs whose keys differ only by case are two jobs. A row with no key is a job
    /// of its own and groups alone.
    /// </summary>
    private static List<OutboxGroup> Coalesce(IReadOnlyList<ClaimOutboxRow> claimed) =>
        [
            .. claimed
                .GroupBy(r => (r.JobNamespace.Trim().ToLowerInvariant(), r.IdempotencyKey?.Trim(), r.IdempotencyKey is null ? r.Id : 0))
                .Select(g =>
                {
                    var ordered = g.OrderBy(static r => r.Id).ToList();
                    return new OutboxGroup(ordered[0], ordered);
                }),
        ];

    /// <summary>
    /// Splits off the members that name a tenant other than the representative's, which the enqueue refuses when they
    /// arrive apart: absorbed into the representative's job, one would read as delivered into another tenant's job. A
    /// member or a representative with no tenant still matches, as at the enqueue. Mismatched is null when none differs.
    /// </summary>
    private static (OutboxGroup Group, OutboxGroup? Mismatched) SplitTenantMismatches(OutboxGroup group)
    {
        var tenant = Tenant(group.Representative);
        var split = group.Rows.ToLookup(row => tenant is not null && Tenant(row) is { } other && other != tenant);
        if (split[true].ToList() is not [var first, ..] mismatched)
        {
            return (group, null);
        }

        return (new OutboxGroup(group.Representative, [.. split[false]]), new OutboxGroup(first, mismatched));
    }

    /// <summary>The row's tenant as the enqueue stores it, trimmed and lowercased.</summary>
    private static string? Tenant(ClaimOutboxRow row) => row.TenantName?.Trim().ToLowerInvariant();

    private async Task ReleaseBestEffortAsync(Guid token, IReadOnlyList<Guid> jobRefs)
    {
        try
        {
            // Uncancellable, because the tick's cancellation is the commonest reason to release.
            await source.ReleaseClaimedAsync(new ReleaseClaimedOutboxCommand(token, jobRefs), CancellationToken.None);
        }
        catch (Exception)
        {
            // Best effort: lease expiry and the token compare-and-swap keep the rows safe.
        }
    }

    /// <summary>
    /// Deterministic target rejections consume the row's budget (reschedule with backoff,
    /// quarantine at threshold): input problems (validation, oversize) plus the ledger's typed
    /// routing/target-state rejections (unknown route, suspended namespace/tenant, unknown tenant)
    /// surfaced as EnqueueRejectedException. Everything else is infrastructure and retried without
    /// consuming budget.
    /// </summary>
    private static bool IsDeterministicRejection(Exception ex) =>
        ex is ArgumentException or PayloadTooLargeException or EnqueueRejectedException;
}
