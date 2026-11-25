namespace Acta;

/// <summary>
/// Raises a child's terminal-outcome latch (<c>sys.child.{ref}</c>) on its parent through
/// <c>raise_job_signal</c>: upserted Set with the JSON envelope, releasing a Suspended parent that waits on it. A finished
/// parent takes the latch too, for a restart of it to read, and is not released. A missing parent is a no-op, and so is a
/// child that no longer holds <c>childStatus</c>, whose next landing raises the latch itself. Serves the C#-side raise
/// sites (operator cancel, retire, reclaim, the maintenance backstop), and names no execution, since one read before
/// the raise may since have been replaced: the parent reads the child's latest result. True when it released the parent.
/// </summary>
internal static class RaiseChildLatch
{
    public const string NamePrefix = "sys.child.";

    /// <summary>
    /// The latch's stored name: the prefix and the child's ref as 32 lowercase hex digits. Every SQL writer builds the same
    /// text from <c>jobs.job_ref</c>, and the parent's wait matches it byte for byte.
    /// </summary>
    public static string Name(Guid childJobRef) => NamePrefix + childJobRef.ToString("N");

    public static async Task<bool> Run(
        SignalsOperations signals,
        Guid childJobRef,
        long parentJobId,
        JobStatusCode childStatus,
        CancellationToken ct
    )
    {
        var envelope = ChildOutcomeEnvelope.Write(childStatus, executionNumber: null);
        var input = new JobControlInput(null, EventReason.SignalReleased, null);
        var outcome = await signals.RaiseJobSignalAsync(
            new RaiseJobSignalCheckpoint(
                parentJobId,
                CheckpointKindCode.Child,
                Name(childJobRef),
                JobPayloadFormat.Json.Id,
                envelope,
                input,
                childJobRef,
                childStatus
            ),
            ct
        );
        return outcome.Action == ControlAction.Applied && outcome.Status == JobStatusCode.Ready;
    }
}
