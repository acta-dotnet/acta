namespace Acta;

/// <summary>
/// The locks the engine takes, behind <c>JobContext.RunWithLock</c> and the concurrency-slot
/// admission (slots taken by the runner after claim; a job that finds every slot held re-arms Ready after the fixed
/// bounce delay), each a row of the <c>locks</c> table in the worker's namespace. No-wait: a single attempt, so the
/// caller owns any retry/backoff.
/// </summary>
internal sealed class LocksOperations(
    AcquireLockHandler acquireLock,
    AcquireLockSlotHandler acquireLockSlot,
    ReserveRateHandler reserveRate,
    ReleaseLockHandler releaseLock
)
{
    /// <summary>The token is null when the lock is currently held; carry it to ReleaseLockAsync.</summary>
    public Task<AcquireLockResponse> AcquireLockAsync(
        int namespaceId,
        string key,
        TimeSpan ttl,
        long ownerJobId,
        CancellationToken ct,
        ExecutionFence? fence = null
    ) => acquireLock.HandleAsync(new AcquireLockCommand(namespaceId, key, ttl, ownerJobId, fence), ct);

    /// <summary>
    /// Takes the lowest-numbered free slot of a concurrency key (limit at least 1) in one round trip: the slots
    /// are numbered 0 .. limit-1, and a slot is free when it has no row or its hold expired (steal on expiry, as
    /// AcquireLockAsync does). The token is null when every slot is held, and also when a racer took the chosen slot
    /// first, which LostRace tells apart: one attempt, never retried here, so the caller decides whether to try again.
    /// The token carries the slot's number for extend and release.
    /// </summary>
    public Task<AcquireLockSlotResponse> AcquireLockSlotAsync(
        int namespaceId,
        string key,
        int limit,
        TimeSpan ttl,
        long ownerJobId,
        CancellationToken ct
    ) => acquireLockSlot.HandleAsync(new AcquireLockSlotCommand(namespaceId, key, limit, ttl, ownerJobId), ct);

    /// <summary>
    /// Asks the GCRA meter of <paramref name="rateName"/> to start the job, a cap on starts: at most
    /// <paramref name="burst"/> at once and the rate times t plus the burst in any t seconds. A new job takes the next
    /// free turn; it starts when its turn has come and the meter allows a start now, and otherwise keeps a turn at the
    /// returned instant, measured on the store's clock so a caller sleeps or re-arms to it without racing the meter.
    /// The meter lapses once both its instants are past, a turn <paramref name="graceSeconds"/> after it; a job back
    /// after its turn was swept takes a new one.
    /// </summary>
    public Task<ReserveRateResponse> ReserveRateAsync(
        int namespaceId,
        string rateName,
        long jobId,
        int intervalMilliseconds,
        int burst,
        int graceSeconds,
        CancellationToken ct
    ) => reserveRate.HandleAsync(new ReserveRateCommand(namespaceId, rateName, jobId, intervalMilliseconds, burst, graceSeconds), ct);

    /// <summary>CAS on the hold token; not released when it had already been stolen/reacquired.</summary>
    public Task<ReleaseLockResponse> ReleaseLockAsync(int namespaceId, LockToken token, CancellationToken ct) =>
        releaseLock.HandleAsync(new ReleaseLockCommand(namespaceId, token), ct);
}
