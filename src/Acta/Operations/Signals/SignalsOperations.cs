namespace Acta;

/// <summary>
/// Durable signals, as the engine raises and waits on them. The kind is <c>Signal</c> for user signals
/// and <c>Child</c> for a child's outcome; both flow through the same checkpoint machinery.
/// </summary>
internal sealed class SignalsOperations(RaiseJobSignalHandler raiseJobSignal, WaitJobSignalHandler waitJobSignal)
{
    /// <summary>
    /// Sets the <c>(job_id, kind_code, name)</c> checkpoint and flips a job suspended on it to Ready. A signal's first raise
    /// wins and one past its wait's deadline is rejected, while a child's latch is rewritten by each landing; a finished
    /// job takes only a child's latch.
    /// </summary>
    public Task<RaiseJobSignalResponse> RaiseJobSignalAsync(RaiseJobSignalCheckpoint raise, CancellationToken ct) =>
        raiseJobSignal.RaiseCheckpointAsync(raise, ct);

    /// <summary>
    /// Reads or arms the checkpoint under a row lock: Set continues with the stored payload, an overdue or Expired
    /// one resolves TimedOut, otherwise a Pending row exists and the job must suspend.
    /// <paramref name="timeoutSeconds"/> (database-clock seconds) or <paramref name="dueAtUtc"/> is stored as the
    /// absolute expiry only when the checkpoint is first armed; neither arms an unbounded wait. Never changes the job's status,
    /// and changes the checkpoint only while <paramref name="fence"/> holds the job.
    /// </summary>
    public Task<WaitJobSignalResponse> WaitJobSignalAsync(
        ExecutionFence fence,
        CheckpointKind kind,
        string name,
        int? timeoutSeconds,
        DateTime? dueAtUtc,
        CancellationToken ct
    ) => waitJobSignal.HandleAsync(new WaitJobSignalCommand(fence, kind, name, timeoutSeconds, dueAtUtc), ct);
}
