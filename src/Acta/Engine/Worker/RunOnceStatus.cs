namespace Acta;

/// <summary>
/// Outcome of a single <c>WorkerExecutor.RunOnceAsync</c> tick.
/// </summary>
internal enum RunOnceStatus : byte
{
    /// <summary>Uninitialized tick outcome.</summary>
    Unspecified = 0,

    /// <summary>Nothing executed this tick: no Ready job was claimable, or the attempt settled nothing.</summary>
    NothingClaimed = 1,

    /// <summary>Claimed and ran a job to terminal <c>Succeeded</c> (or settled a permanent job firing back to <c>Idle</c>).</summary>
    Succeeded = 2,

    /// <summary>Claimed a job that settled <c>Cancelled</c> (handler cancel, strict deadline, or retired definition).</summary>
    Cancelled = 3,

    /// <summary>Claimed and ran a job that settled terminal <c>Failed</c> (or failed a permanent job firing back to <c>Idle</c>).</summary>
    Failed = 4,

    /// <summary>Claimed and ran a job whose attempt failed with retry budget remaining and re-armed <c>Ready</c> with backoff.</summary>
    Retrying = 5,

    /// <summary>Claimed and ran a job whose handler parked on a durable sleep, signal wait, or child wait.</summary>
    Suspended = 6,

    /// <summary>Claimed and ran a job whose handler parked in <c>Paused</c> via <c>PauseAsync</c>.</summary>
    Paused = 7,

    /// <summary>Claimed and ran a job whose handler re-armed <c>Ready</c> via <c>RescheduleAsync</c> or <c>RescheduleUntilAsync</c>.</summary>
    Rescheduled = 8,

    /// <summary>Claimed a job that re-armed <c>Ready</c> without running its handler (concurrency/rate gate or worker hand-back).</summary>
    Bounced = 9,
}
