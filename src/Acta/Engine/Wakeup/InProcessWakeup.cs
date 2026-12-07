using System.Collections.Concurrent;

namespace Acta;

/// <summary>
/// Default <see cref="IWorkerWakeup"/>, registered unconditionally (an enqueue-only process publishes to no waiters):
/// same-process signaling with one <see cref="AsyncWakeSignal"/> per channel, and an
/// <see cref="WorkerWakeupChannel.AllWorkerNamespaces"/> wake sets each known non-job channel. Worker-namespace
/// channels allocate on publish so a wake ahead of the first wait latches; job-completion waiters live in a numeric
/// dictionary, broadcast to every concurrent waiter on completion, and are removed when the last waiter leaves.
/// Cross-process reach needs a transport.
/// </summary>
internal sealed class InProcessWakeup : IWorkerWakeup
{
    private sealed class Entry(WorkerWakeupChannelKind kind)
    {
        private const int Retired = -1;

        public readonly AsyncWakeSignal Signal = new();
        public readonly WorkerWakeupChannelKind Kind = kind;
        private int _waiters;

        /// <summary>
        /// Claims a waiter slot unless another thread already retired this entry for dictionary removal.
        /// </summary>
        public bool TryEnter()
        {
            while (true)
            {
                var current = Volatile.Read(ref _waiters);
                if (current < 0)
                {
                    return false;
                }

                if (Interlocked.CompareExchange(ref _waiters, current + 1, current) == current)
                {
                    return true;
                }
            }
        }

        /// <summary>
        /// Releases a waiter slot; returns <c>true</c> only for the sole waiter that transitions the entry to
        /// <see cref="Retired"/> so the caller can remove it from the dictionary without racing a new arrival.
        /// </summary>
        public bool ReleaseAndTryRetire()
        {
            while (true)
            {
                var current = Volatile.Read(ref _waiters);
                var next = current == 1 ? Retired : current - 1;
                if (Interlocked.CompareExchange(ref _waiters, next, current) == current)
                {
                    return next == Retired;
                }
            }
        }
    }

    private readonly ConcurrentDictionary<string, Entry> _channels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, Entry> _jobWaiters = new();
    private int _jobWaiterCount;

    /// <summary>True while at least one local caller is awaiting a job-completion wake.</summary>
    internal bool HasJobWaiters => Volatile.Read(ref _jobWaiterCount) > 0;

    /// <summary>Wakes every local waiter for <paramref name="jobId"/> without formatting a channel string.</summary>
    internal void WakeJob(long jobId)
    {
        if (Volatile.Read(ref _jobWaiterCount) > 0 && _jobWaiters.TryGetValue(jobId, out var entry))
        {
            entry.Signal.SetAll();
        }
    }

    /// <summary>Synchronously wakes local waiters for <paramref name="channel"/> without allocating a task.</summary>
    internal void WakeLocal(WorkerWakeupChannel channel)
    {
        if (channel.Kind == WorkerWakeupChannelKind.AllWorkerNamespaces)
        {
            foreach (var entry in _channels.Values)
            {
                entry.Signal.Set();
            }
        }
        else if (channel.AllocatesOnPublish)
        {
            _channels.GetOrAdd(channel.Name, static (_, kind) => new Entry(kind), channel.Kind).Signal.Set();
        }
        else if (Volatile.Read(ref _jobWaiterCount) > 0 && TryParseJobId(channel.Name, out var jobId))
        {
            if (_jobWaiters.TryGetValue(jobId, out var entry))
            {
                entry.Signal.SetAll();
            }
        }
    }

    public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default)
    {
        WakeLocal(channel);
        return ValueTask.CompletedTask;
    }

    public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct)
    {
        if (channel.AllocatesOnPublish)
        {
            var entry = _channels.GetOrAdd(channel.Name, static (_, kind) => new Entry(kind), channel.Kind);
            return entry.Signal.WaitAsync(timeout, ct);
        }

        if (!TryParseJobId(channel.Name, out var jobId))
        {
            return new ValueTask<WorkerWakeupWaitStatus>(WorkerWakeupWaitStatus.TimedOut);
        }

        return WaitJobAsync(jobId, timeout, ct);
    }

    private async ValueTask<WorkerWakeupWaitStatus> WaitJobAsync(long jobId, TimeSpan timeout, CancellationToken ct)
    {
        Entry entry;
        while (true)
        {
            var candidate = _jobWaiters.GetOrAdd(jobId, static _ => new Entry(WorkerWakeupChannelKind.JobCompletion));
            if (candidate.TryEnter())
            {
                entry = candidate;
                break;
            }

            // A departing waiter retired this entry and is still removing it; help evict it and register a live one.
            ((ICollection<KeyValuePair<long, Entry>>)_jobWaiters).Remove(new KeyValuePair<long, Entry>(jobId, candidate));
        }

        Interlocked.Increment(ref _jobWaiterCount);
        try
        {
            return await entry.Signal.WaitAsync(timeout, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _jobWaiterCount);
            if (entry.ReleaseAndTryRetire())
            {
                ((ICollection<KeyValuePair<long, Entry>>)_jobWaiters).Remove(new KeyValuePair<long, Entry>(jobId, entry));
            }
        }
    }

    private static bool TryParseJobId(string name, out long jobId)
    {
        if (
            name.StartsWith(WorkerWakeupChannel.JobCompletionPrefix, StringComparison.Ordinal)
            && long.TryParse(name.AsSpan(WorkerWakeupChannel.JobCompletionPrefix.Length), out jobId)
            && jobId > 0
        )
        {
            return true;
        }
        jobId = 0;
        return false;
    }
}

/// <summary>
/// Auto-reset, coalescing async wake event. <see cref="Set"/> completes one pending waiter (or latches one wake when
/// none is pending); <see cref="SetAll"/> broadcasts to every pending waiter.
/// </summary>
internal sealed class AsyncWakeSignal
{
    private static readonly TimeSpan MaxWaitTimeout = TimeSpan.FromMilliseconds(int.MaxValue - 1);

    private readonly System.Threading.Lock _gate = new();
    private readonly Queue<TaskCompletionSource> _waiters = new();
    private bool _latched;

    public void Set()
    {
        while (true)
        {
            TaskCompletionSource? candidate = null;
            lock (_gate)
            {
                while (_waiters.Count > 0 && _waiters.Peek().Task.IsCompleted)
                {
                    _waiters.Dequeue();
                }

                if (_waiters.Count > 0)
                {
                    candidate = _waiters.Dequeue();
                }
                else
                {
                    _latched = true;
                    return;
                }
            }

            // A false result means the waiter retired itself between dequeue and here; loop so the
            // signal lands on the next live waiter (or the latch) instead of vanishing.
            if (candidate.TrySetResult())
            {
                return;
            }
        }
    }

    public void SetAll()
    {
        while (true)
        {
            List<TaskCompletionSource>? candidates = null;
            lock (_gate)
            {
                while (_waiters.Count > 0)
                {
                    var candidate = _waiters.Dequeue();
                    if (!candidate.Task.IsCompleted)
                    {
                        (candidates ??= []).Add(candidate);
                    }
                }

                if (candidates is null)
                {
                    _latched = true;
                    return;
                }
            }

            var wokeAny = false;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].TrySetResult())
                {
                    wokeAny = true;
                }
            }

            if (wokeAny)
            {
                return;
            }
        }
    }

    public ValueTask<WorkerWakeupWaitStatus> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        TaskCompletionSource waiter;
        lock (_gate)
        {
            if (_latched)
            {
                _latched = false;
                return new ValueTask<WorkerWakeupWaitStatus>(WorkerWakeupWaitStatus.Signaled);
            }

            while (_waiters.Count > 0 && _waiters.Peek().Task.IsCompleted)
            {
                _waiters.Dequeue();
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Enqueue(waiter);
        }

        return WaitQueuedAsync(waiter, timeout, ct);
    }

    private static async ValueTask<WorkerWakeupWaitStatus> WaitQueuedAsync(
        TaskCompletionSource waiter,
        TimeSpan timeout,
        CancellationToken ct
    )
    {
        try
        {
            await waiter.Task.WaitAsync(NormalizeTimeout(timeout), ct);
            return WorkerWakeupWaitStatus.Signaled;
        }
        catch (TimeoutException)
        {
            return waiter.TrySetCanceled(CancellationToken.None) ? WorkerWakeupWaitStatus.TimedOut : WorkerWakeupWaitStatus.Signaled;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!waiter.TrySetCanceled(ct))
            {
                return WorkerWakeupWaitStatus.Signaled;
            }
            throw;
        }
    }

    private static TimeSpan NormalizeTimeout(TimeSpan timeout) =>
        timeout == Timeout.InfiniteTimeSpan || timeout > MaxWaitTimeout ? Timeout.InfiniteTimeSpan
        : timeout < TimeSpan.Zero ? TimeSpan.Zero
        : timeout;
}
