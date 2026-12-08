namespace Acta;

/// <summary>
/// Per-row reschedule outcome: the row's own incremented failure count, the backoff duration in whole
/// seconds the source database adds to its own clock (<c>next_attempt = source_db_now + BackoffSeconds</c>,
/// so eligibility is anchored to the source clock, not the ledger clock), and the bounded error.
/// </summary>
internal readonly struct OutboxReschedule
{
    public readonly Guid JobRef;
    public readonly int FailureCount;
    public readonly int BackoffSeconds;
    public readonly string LastError;

    public OutboxReschedule(Guid JobRef, int FailureCount, int BackoffSeconds, string LastError)
    {
        this.JobRef = JobRef;
        this.FailureCount = FailureCount;
        this.BackoffSeconds = BackoffSeconds;
        this.LastError = LastError;
    }
}
