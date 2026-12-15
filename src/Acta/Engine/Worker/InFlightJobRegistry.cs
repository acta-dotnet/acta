using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Acta;

/// <summary>
/// Every claim this worker holds, from the claim to its completion write: the set the heartbeat renews, so a row no
/// entry holds lapses to recovery. Keyed by execution: only a claim moves a job's execution number, so a key names one
/// claim, and an older attempt still unwinding never shares an entry with the claim that replaced it.
/// </summary>
internal sealed class InFlightJobRegistry
{
    private readonly ConcurrentDictionary<(long JobId, long ExecutionNumber), InFlightJob> _entries = new();
    private int _count;
    private int _holdingPermit;
    private long _handlerEmaTicks = -1;
    private long _handlersFinished;

    public InFlightJobRegistry(JobsOptions options)
    {
        var executors = options.MaxConcurrentExecutors;
        MaxPrefetch = Math.Clamp(options.Advanced.PrefetchSlots, 0, Math.Min(executors, 64));
        var totalPermits = executors + MaxPrefetch;
        Permits = new SemaphoreSlim(options.EffectiveMinConcurrentExecutors, totalPermits);
        Claimed = Channel.CreateBounded<InFlightJob>(new BoundedChannelOptions(totalPermits) { SingleWriter = true, SingleReader = false });
        // Room for a full batch and the executors behind it, so a batch can grow while the finalizers write.
        Completed = Channel.CreateBounded<InFlightJob>(
            new BoundedChannelOptions(WorkerFinalizer.MaxBatch + executors) { SingleWriter = false, SingleReader = true }
        );
    }

    /// <summary>Maximum prefetched claims allowed above <see cref="JobsOptions.MaxConcurrentExecutors"/> while backlog is full.</summary>
    public int MaxPrefetch { get; }

    /// <summary>
    /// Exponential moving average of observed handler execution time in <see cref="System.Diagnostics.Stopwatch"/> ticks,
    /// or -1 before any handler has completed on this worker.
    /// </summary>
    public long HandlerEmaTicks => Volatile.Read(ref _handlerEmaTicks);

    /// <summary>Handlers that have run to their end on this worker, whatever their outcome.</summary>
    public long HandlersFinished => Interlocked.Read(ref _handlersFinished);

    /// <summary>Records one completed handler's elapsed <see cref="System.Diagnostics.Stopwatch"/> ticks.</summary>
    public void RecordHandlerDuration(long elapsedTicks)
    {
        var sample = elapsedTicks < 0 ? 0 : elapsedTicks;
        var prev = Volatile.Read(ref _handlerEmaTicks);
        var next = prev < 0 ? sample : prev + ((sample - prev) >> 3);
        Volatile.Write(ref _handlerEmaTicks, next);
        Interlocked.Increment(ref _handlersFinished);
    }

    /// <summary>
    /// One per entry from its claim until its executor lets it go, so claiming never outruns the executors: a claim
    /// takes a row only for a free executor. A worker left at its default executors starts with fewer permits than its
    /// most, and the claimer adds and removes them as it changes the executors in use.
    /// </summary>
    public SemaphoreSlim Permits { get; }

    /// <summary>The claimer's hand-off to the executors, as large as the permits so a write never blocks.</summary>
    public Channel<InFlightJob> Claimed { get; }

    /// <summary>
    /// The executors' hand-off to the finalizer: when the writes fall behind it fills, the executors wait on it with
    /// their permits held, and the claimer stops.
    /// </summary>
    public Channel<InFlightJob> Completed { get; }

    public bool TryAdd(InFlightJob entry)
    {
        if (_entries.TryAdd(entry.Key, entry))
        {
            Interlocked.Increment(ref _count);
            if (entry.HoldsPermit)
            {
                Interlocked.Increment(ref _holdingPermit);
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Removes <paramref name="entry"/> if it is the one registered under its key, returns its permit if it holds one,
    /// and disposes it.
    /// </summary>
    public void Remove(InFlightJob entry)
    {
        if (_entries.TryRemove(new KeyValuePair<(long, long), InFlightJob>(entry.Key, entry)))
        {
            Interlocked.Decrement(ref _count);
        }
        ReleasePermit(entry);
        entry.Dispose();
    }

    /// <summary>Returns <paramref name="entry"/>'s permit if it holds one, while the entry stays held.</summary>
    public void ReleasePermit(InFlightJob entry)
    {
        if (TakePermit(entry))
        {
            Permits.Release();
        }
    }

    /// <summary>
    /// Takes <paramref name="entry"/>'s permit off it without returning it to <see cref="Permits"/>: true when it held
    /// one, which the caller then returns or retires.
    /// </summary>
    public bool TakePermit(InFlightJob entry)
    {
        if (!entry.ReleasePermit())
        {
            return false;
        }

        Interlocked.Decrement(ref _holdingPermit);
        return true;
    }

    public InFlightJob[] Snapshot() => [.. _entries.Values];

    public int Count() => Volatile.Read(ref _count);

    /// <summary>The entries an executor runs or will run: one whose write is still under way has given its permit back.</summary>
    public int CountHoldingPermit() => Volatile.Read(ref _holdingPermit);

    public int Count(InFlightJobState state) => _entries.Values.Count(entry => entry.State == state);
}
