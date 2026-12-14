using System.Collections.Concurrent;
using System.Diagnostics;

namespace Acta;

/// <summary>
/// One claim this worker holds, from the claim to its completion write: a single attempt source cancelled by the host
/// token, the execution timeout, or the lease deadline (monitored by a single lazy per-job <see cref="Timer"/> reset to
/// the earliest deadline), plus any locks the attempt holds. A single-shot entry, built without a runway, has no lease
/// deadline so a debugger pause never finds it cancelled on resume.
/// </summary>
internal sealed class InFlightJob : IDisposable
{
    private const int CauseNone = 0;
    private const int CauseTimedOut = 1;
    private const int CauseOther = 2;

    private static readonly TimeSpan MaxTimerInterval = TimeSpan.FromDays(1);

    private readonly CancellationTokenSource _attempt = new();
    private readonly CancellationTokenRegistration _hostRegistration;
    private readonly bool _hasLease;

    // Each held lock's own deadline, as a Stopwatch timestamp; allocated only when an attempt acquires a lock.
    private ConcurrentDictionary<LockToken, long>? _heldLocks;

    // Orders deadline moves so a renewal, timeout arm, and lock acquire racing each other never arm a stale timer last.
    private readonly Lock _deadlineGate = new();
    private Timer? _deadlineTimer;
    private volatile InFlightJobState _state;
    private int _permit;
    private int _cancelCause;
    private bool _disposed;

    // When a beat first saw the execution timeout fired, as a Stopwatch timestamp: zero until one has, and
    // OutranReported once OutranTimeout answered true.
    private long _timeoutSeenAt;
    private const long OutranReported = -1;

    // The execution lease's own deadline, the earliest of it and the locks', and the execution timeout deadline;
    // all Stopwatch timestamps.
    private long _executionDeadline = long.MaxValue;
    private long _leaseDeadline = long.MaxValue;
    private long _timeoutDeadline = long.MaxValue;

    public InFlightJob(
        ClaimedJob claim,
        TimeSpan? leaseRunway,
        CancellationToken hostCt,
        bool holdsPermit = false,
        bool isPrefetched = false
    )
    {
        Claim = claim;
        IsPrefetched = isPrefetched;
        ClaimedAtTimestamp = Stopwatch.GetTimestamp();
        HostToken = hostCt;
        _permit = holdsPermit ? 1 : 0;
        _hasLease = leaseRunway is not null;
        AttemptToken = _attempt.Token;
        if (hostCt.CanBeCanceled)
        {
            _hostRegistration = hostCt.UnsafeRegister(static state => ((InFlightJob)state!).CancelWithCause(CauseOther), this);
        }
        if (leaseRunway is { } runway)
        {
            ArmLease(runway);
        }
    }

    /// <summary>
    /// How long past a lease's request start an attempt runs: the TTL less an unwind margin of half the base runway
    /// (TTL - HeartbeatInterval), which is the midpoint of the two. The margin stays below the runway a healthy attempt
    /// has left before each renewal for every config the validator permits (TTL at least twice the interval), and the
    /// other half is the handler's window to observe cancellation and unwind before the lease lapses.
    /// </summary>
    public static TimeSpan LeaseRunway(JobsOptions options) =>
        (TimeSpan.FromSeconds(options.Advanced.LeaseTtlSeconds) + options.Advanced.HeartbeatInterval) / 2;

    public ClaimedJob Claim { get; }

    /// <summary>Whether this claim was prefetched ahead of busy executors and should hand back unrun on drain.</summary>
    public bool IsPrefetched { get; }

    public bool HoldsPermit => Volatile.Read(ref _permit) == 1;

    /// <summary>Monotonic <see cref="Stopwatch"/> timestamp when this entry was claimed, for prefetch dwell enforcement.</summary>
    public long ClaimedAtTimestamp { get; }

    public (long JobId, long ExecutionNumber) Key => (Claim.JobId, Claim.ExecutionNumber);

    /// <summary>The descriptor the executor ran it under; null for a claim handed back unrun.</summary>
    public JobDescriptor? Descriptor { get; set; }

    public RuntimeJobContext? Context { get; set; }

    public ExecutionCompletion? Completion { get; set; }

    public InFlightJobState State
    {
        get => _state;
        set => _state = value;
    }

    public CancellationToken AttemptToken { get; }

    /// <summary>The worker's hard-stop token (distinct from drain and per-attempt cancellation).</summary>
    public CancellationToken HostToken { get; }

    /// <summary>
    /// Whether the cancellation came from the execution-timeout deadline (not an external cancel or lease steal),
    /// so the runner records a timeout distinctly and routes it through the retry budget.
    /// </summary>
    public bool TimedOut => Volatile.Read(ref _cancelCause) == CauseTimedOut;

    /// <summary>
    /// Moves the execution lease's deadline <paramref name="delay"/> out, replacing the earlier one, and re-arms the
    /// earliest lease deadline the entry holds, cancelling at once when no runway is left; a no-op without a lease
    /// deadline or after disposal.
    /// </summary>
    public void ArmLease(TimeSpan delay)
    {
        if (!_hasLease)
        {
            return;
        }

        int expiredCause;
        lock (_deadlineGate)
        {
            if (_disposed)
            {
                return;
            }

            _executionDeadline = DeadlineAfter(delay);
            expiredCause = ArmEarliestLeaseUnderLock();
        }

        if (expiredCause != CauseNone)
        {
            CancelWithCause(expiredCause);
        }
    }

    /// <summary>
    /// Moves the deadline of each still-held lock in <paramref name="renewed"/> <paramref name="delay"/> out, then re-arms
    /// the earliest lease deadline the entry holds.
    /// </summary>
    public void ConfirmLocks(IEnumerable<LockToken> renewed, TimeSpan delay)
    {
        int expiredCause;
        lock (_deadlineGate)
        {
            if (_disposed)
            {
                return;
            }

            if (_heldLocks is { } locks)
            {
                var deadline = DeadlineAfter(delay);
                foreach (var token in renewed)
                {
                    if (locks.ContainsKey(token))
                    {
                        locks[token] = deadline;
                    }
                }
            }
            expiredCause = ArmEarliestLeaseUnderLock();
        }

        if (expiredCause != CauseNone)
        {
            CancelWithCause(expiredCause);
        }
    }

    /// <summary>How long the attempt has before its lease deadline fires, negative once it has; null without one.</summary>
    public TimeSpan? LeaseHeadroom =>
        !_hasLease ? null : Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), Volatile.Read(ref _leaseDeadline));

    /// <summary>Arms the execution timeout; a zero or negative delay cancels immediately with timeout classification.</summary>
    public void ArmTimeout(TimeSpan delay)
    {
        int expiredCause;
        lock (_deadlineGate)
        {
            if (_disposed)
            {
                return;
            }

            _timeoutDeadline = DeadlineAfter(delay);
            expiredCause = ArmEarliestTimerUnderLock();
        }

        if (expiredCause != CauseNone)
        {
            CancelWithCause(expiredCause);
        }
    }

    /// <summary>
    /// True once, at the first beat that finds the attempt still running a whole <paramref name="runway"/> after a beat
    /// first saw its execution timeout fired: its handler ignores its token. Counted from a beat, not from the timer,
    /// so a timer that fired late takes nothing from the handler's time to unwind. Never true without a lease deadline,
    /// nor once the handler returned. Only the heartbeat calls it, one beat at a time.
    /// </summary>
    public bool OutranTimeout(TimeSpan runway)
    {
        if (!_hasLease || _state != InFlightJobState.Executing || !TimedOut || _timeoutSeenAt == OutranReported)
        {
            return false;
        }

        if (_timeoutSeenAt == 0)
        {
            _timeoutSeenAt = Stopwatch.GetTimestamp();
            return false;
        }

        if (Stopwatch.GetElapsedTime(_timeoutSeenAt) <= runway)
        {
            return false;
        }

        _timeoutSeenAt = OutranReported;
        return true;
    }

    /// <summary>True exactly once for an entry built holding one of the registry's permits, so every exit may call it.</summary>
    public bool ReleasePermit() => Interlocked.Exchange(ref _permit, 0) == 1;

    /// <summary>
    /// Tracks a lock the attempt acquired, so the heartbeat renews it, with <paramref name="runway"/> left before its
    /// lease runs out: the lease runway less the time since the acquire's request started, or null for an attempt
    /// without a lease deadline. An acquire whose answer came late may hand over a hold already near its expiry, and the
    /// attempt must stop before another holder can take it.
    /// </summary>
    public void TrackLock(LockToken token, TimeSpan? runway)
    {
        int expiredCause;
        lock (_deadlineGate)
        {
            if (_disposed)
            {
                return;
            }

            _heldLocks ??= new ConcurrentDictionary<LockToken, long>();
            _heldLocks[token] = runway is { } left ? DeadlineAfter(left) : long.MaxValue;
            expiredCause = ArmEarliestLeaseUnderLock();
        }

        if (expiredCause != CauseNone)
        {
            CancelWithCause(expiredCause);
        }
    }

    /// <summary>
    /// Stop tracking a lock the handler released, so the heartbeat no longer renews it and a release is never
    /// mistaken for a steal, and drop its deadline. Called before the store release so the two never race.
    /// </summary>
    public void UntrackLock(LockToken token)
    {
        var expiredCause = CauseNone;
        lock (_deadlineGate)
        {
            if (!_disposed && _heldLocks is { } locks && locks.TryRemove(token, out _))
            {
                expiredCause = ArmEarliestLeaseUnderLock();
            }
        }

        if (expiredCause != CauseNone)
        {
            CancelWithCause(expiredCause);
        }
    }

    /// <summary>
    /// Whether the attempt still holds <paramref name="token"/>, used to tell a genuine steal (still
    /// tracked) from a normal release (already untracked) when a renewal misses it.
    /// </summary>
    public bool Holds(LockToken token) => _heldLocks is { } locks && locks.ContainsKey(token);

    /// <summary>
    /// Snapshot of the locks currently held by this attempt, safe to enumerate while the handler
    /// thread adds or removes locks.
    /// </summary>
    public IReadOnlyCollection<LockToken> HeldLocks => _heldLocks is { IsEmpty: false } locks ? [.. locks.Keys] : [];

    /// <summary>
    /// Cancel the attempt's token. Swallows <see cref="ObjectDisposedException"/> so a heartbeat tick racing the
    /// completing entry's dispose is a no-op rather than a fault.
    /// </summary>
    public void Cancel() => CancelWithCause(CauseOther);

    public void Dispose()
    {
        Timer? timer;
        lock (_deadlineGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            timer = _deadlineTimer;
            _deadlineTimer = null;
        }

        timer?.Dispose();
        _hostRegistration.Dispose();
        _attempt.Dispose();
    }

    private static long DeadlineAfter(TimeSpan delay)
    {
        if (delay >= TimeSpan.FromDays(3650))
        {
            return long.MaxValue;
        }

        return Stopwatch.GetTimestamp() + (long)(delay.TotalSeconds * Stopwatch.Frequency);
    }

    private int ArmEarliestLeaseUnderLock()
    {
        if (!_hasLease)
        {
            return CauseNone;
        }

        var deadline = _executionDeadline;
        if (_heldLocks is { } locks)
        {
            foreach (var (_, lockDeadline) in locks)
            {
                deadline = Math.Min(deadline, lockDeadline);
            }
        }

        Volatile.Write(ref _leaseDeadline, deadline);
        return ArmEarliestTimerUnderLock();
    }

    private int ArmEarliestTimerUnderLock()
    {
        var lease = _hasLease ? Volatile.Read(ref _leaseDeadline) : long.MaxValue;
        var earliest = Math.Min(lease, _timeoutDeadline);
        if (earliest == long.MaxValue)
        {
            _deadlineTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return CauseNone;
        }

        var remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), earliest);
        if (remaining <= TimeSpan.Zero)
        {
            _deadlineTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return _timeoutDeadline <= earliest ? CauseTimedOut : CauseOther;
        }

        var due =
            remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1)
            : remaining > MaxTimerInterval ? MaxTimerInterval
            : remaining;
        if (_deadlineTimer is null)
        {
            _deadlineTimer = new Timer(OnDeadlineTimer, this, due, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _deadlineTimer.Change(due, Timeout.InfiniteTimeSpan);
        }

        return CauseNone;
    }

    private static void OnDeadlineTimer(object? state) => ((InFlightJob)state!).OnDeadlineElapsed();

    private void OnDeadlineElapsed()
    {
        int cause;
        lock (_deadlineGate)
        {
            if (_disposed || _attempt.IsCancellationRequested)
            {
                return;
            }

            cause = ArmEarliestTimerUnderLock();
            if (cause == CauseNone)
            {
                return;
            }
        }

        CancelWithCause(cause);
    }

    private void CancelWithCause(int cause)
    {
        Interlocked.CompareExchange(ref _cancelCause, cause, CauseNone);
        try
        {
            _attempt.Cancel();
        }
        catch (ObjectDisposedException) { }
        catch (AggregateException)
        {
            // A handler's cancellation callback threw during deadline cancellation; keep the token signalled
            // without bringing down the ThreadPool timer worker or starving sibling jobs.
        }
    }
}
