namespace Acta.Tests.EntityFrameworkCore;

/// <summary>Records each wake and runs <see cref="OnWake"/> inside it, so a spec reads what was committed when it came.</summary>
public sealed class RecordingWakeup : IWorkerWakeup
{
    private int _wakes;

    public int Wakes => Volatile.Read(ref _wakes);

    public Func<Task>? OnWake { get; set; }

    public async ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _wakes);
        if (OnWake is { } hook)
        {
            await hook();
        }
    }

    /// <summary>The specs that use this run no claim loop and wait on no job, so nothing waits here.</summary>
    public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
        throw new NotSupportedException("A spec with a recording wakeup waits on nothing.");
}
