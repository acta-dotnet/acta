namespace Acta.Tests.EntityFrameworkCore;

/// <summary>A wake transport that fails every publish with <paramref name="failure"/>.</summary>
public sealed class ThrowingWakeup(Exception failure) : IWorkerWakeup
{
    public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default) =>
        ValueTask.FromException(failure);

    /// <summary>The specs that use this wait on nothing.</summary>
    public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
        throw new NotSupportedException("A spec with a throwing wakeup waits on nothing.");
}
