using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Acta;

internal sealed partial class RuntimeJobContext
{
    private protected override async Task<(Guid HoldToken, long FencingToken)?> AcquireLockCoreAsync(string key, CancellationToken ct)
    {
        var requestedAt = Stopwatch.GetTimestamp();
        var taken = await FencedAsync(() =>
            locks.AcquireLockAsync(namespaceId, LockKey(key), TimeSpan.FromSeconds(leaseTtlSeconds), JobId, ct, Fence)
        );
        if (taken.Token is { } held)
        {
            // Register so the heartbeat renews this handler-acquired lock for as long as the
            // critical section runs; without it a long action would outlive the lease TTL and the lock
            // could be stolen mid-section.
            TrackLock(held, requestedAt);
            return (held.HoldToken, taken.FencingToken);
        }
        return null;
    }

    /// <summary>
    /// Tracks a hold from the moment its acquire's request started, the latest its lease can have begun, so a late
    /// answer counts against its runway and one that came too late cancels the attempt before it relies on the hold.
    /// </summary>
    private void TrackLock(LockToken held, long requestedAt) =>
        inFlightJob?.TrackLock(held, leaseRunway - Stopwatch.GetElapsedTime(requestedAt));

    private protected override Task ReleaseLockCoreAsync(string key, Guid holdToken, CancellationToken ct)
    {
        var token = new LockToken(LockKind.Lock, LockKey(key), 0, holdToken);
        // Untrack before the store release so a heartbeat tick racing this release sees Holds()==false
        // and does not mistake the normal release for a steal.
        inFlightJob?.UntrackLock(token);
        return locks.ReleaseLockAsync(namespaceId, token, ct);
    }

    private protected override void OnLockReleaseFailure(string key, Exception exception) =>
        RecordLockReleaseFailure("handler", $"'{LockKey(key)}'", exception);

    private LockToken? _concurrencySlotToken;

    /// <summary>
    /// Concurrency-slot admission, taken by the runner after the start CAS and before the handler.
    /// The key owns slots 0..limit-1, a kind apart from RunWithLockAsync's locks, so a lock and a concurrency key that
    /// are the same text never meet; limit 1 is slot 0 alone, the mutex. The key is the stored key, exact, so two keys that differ only by case
    /// are two groups, and one the SQL door stored outside the API's key rule still runs.
    /// </summary>
    internal async Task<bool> TryAcquireConcurrencySlotAsync(string concurrencyKey, int limit, CancellationToken ct)
    {
        // A lost race is a slot another admission took just now, so the next try reads past it, and limit lost
        // races mean every slot was taken. Only a try that finds every slot held turns the job away sooner.
        for (var tries = 0; tries < limit; tries++)
        {
            var requestedAt = Stopwatch.GetTimestamp();
            var slot = await locks.AcquireLockSlotAsync(
                namespaceId,
                concurrencyKey,
                limit,
                TimeSpan.FromSeconds(leaseTtlSeconds),
                JobId,
                ct
            );
            if (slot.Token is { } held)
            {
                TrackLock(held, requestedAt);
                _concurrencySlotToken = held;
                return true;
            }
            if (!slot.LostRace)
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Rate admission, taken by the runner after the concurrency slot and before the handler. The meter is a row of its
    /// own kind, apart from locks and concurrency slots, and holds nothing: it is moved, never acquired, so there is no
    /// release. The meter is a name, folded to lowercase; a definition's own name may be a system job's. The grace a
    /// booked turn gets before the sweep may take it is a constant, not the lease TTL: the turn is decoded as expiry
    /// minus grace, so a value moving with worker settings would shift every booked turn.
    /// </summary>
    internal Task<ReserveRateResponse> ReserveRateAsync(string rateName, RateLimitSpec rate, CancellationToken ct) =>
        locks.ReserveRateAsync(
            namespaceId,
            NameSyntax.Canonicalize(rateName, nameof(rateName), JobDefinitionRegistration.MaxRateNameLength),
            JobId,
            rate.IntervalMilliseconds,
            rate.Burst,
            RateReservationGraceSeconds,
            ct
        );

    /// <summary>
    /// How long a booked rate turn outlives its instant before the lock expiry sweep may take it:
    /// fifteen minutes, longer than any default lease, and fixed so it never moves with settings.
    /// </summary>
    internal const int RateReservationGraceSeconds = 900;

    internal async Task ReleaseConcurrencySlotAsync(CancellationToken ct)
    {
        if (_concurrencySlotToken is not { } token)
        {
            return;
        }
        _concurrencySlotToken = null;
        inFlightJob?.UntrackLock(token);
        try
        {
            await locks.ReleaseLockAsync(namespaceId, token, ct);
        }
        catch (Exception ex)
        {
            RecordLockReleaseFailure("concurrency_slot", $"'{token.Key}' slot {token.Slot}", ex);
        }
    }

    /// <summary>Logs and counts a release that failed; the lock is named by its key, and a slot by its number too.</summary>
    private void RecordLockReleaseFailure(string lockKind, string lockKey, Exception exception)
    {
        if (_log.IsEnabled(LogLevel.Warning))
        {
            ActaLog.LockReleaseFailed(_log, exception, $"{lockKind} lock {lockKey}", JobRef.ToString());
        }
        metrics?.RecordLockReleaseFailure(JobNamespace, JobName, lockKind, exception.GetType().Name);
    }

    /// <summary>A RunWithLockAsync key as its lock stores it: the key exact. A lock stops at the namespace, as a concurrency slot and a rate meter do.</summary>
    private static string LockKey(string key) => KeySyntax.Canonicalize(key, nameof(key));
}
