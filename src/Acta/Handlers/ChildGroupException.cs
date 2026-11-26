namespace Acta;

/// <summary>
/// Thrown by the ThrowIfAnyFailed escalation on a WaitChildrenAsync or MapAsync outcome when at least one
/// child job did not land Succeeded. Carries the non-succeeded child outcomes (failed, cancelled, or
/// timed out); the group wait itself never throws. A handler that lets it escape fails at once, with no retry.
/// </summary>
/// <remarks>
/// Builds the exception from the non-succeeded child outcomes that triggered the escalation.
/// </remarks>
public sealed class ChildGroupException(IReadOnlyList<JobOutcome> failed) : ActaException(BuildMessage(failed))
{
    /// <summary>The non-succeeded child outcomes (failed, cancelled, or timed out).</summary>
    public IReadOnlyList<JobOutcome> Failed { get; } = failed;

    /// <summary>
    /// A timed-out child is labelled by the wait that gave up on it, not by the Cancelled status
    /// Acta then drove it to: an operator reading this message needs to know the group ran out of
    /// time, and "Cancelled" alone reads as somebody's deliberate stop.
    /// </summary>
    private static string BuildMessage(IReadOnlyList<JobOutcome> failed)
    {
        ArgumentNullException.ThrowIfNull(failed);
        var children = string.Join(", ", failed.Select(o => $"{o.JobRef.Bare}:{(o.TimedOut ? "TimedOut" : o.Status.ToString())}"));
        return $"{failed.Count} child job(s) did not succeed: {children}.";
    }
}
