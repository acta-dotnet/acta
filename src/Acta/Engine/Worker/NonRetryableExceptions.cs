namespace Acta;

/// <summary>
/// The exceptions that end a job at once instead of retrying it: Acta's built-in list, and the types a host declared with
/// <see cref="IActaBuilder.DoNotRetry{TException}"/>, which a <c>sys.</c> job ignores. One instance serves a worker's
/// completions and its handlers' <see cref="JobContext.EndsJob"/>, so the two answer alike.
/// </summary>
internal sealed class NonRetryableExceptions(Type[] declared)
{
    /// <summary>
    /// A failure retrying cannot change: a programming error, a failed at-most-once step that throws again on every
    /// replay, a handler DI cannot build from the same registrations, a finished body whose result could not be
    /// recorded, a handler that went on after its own control flow or let it out wrapped, or a waited job's failure,
    /// missing result or expired wait rethrown (ThrowIfFailed, ThrowIfAnyFailed, ThrowIfTimedOut, ValueOrThrow), which a
    /// replay reads from the same checkpoint. It lands terminal Failed through the same completion branch as
    /// ctx.FailAsync, leaving the retry budget untouched.
    /// </summary>
    internal static bool IsBuiltIn(Exception ex) =>
        ex
            is NotImplementedException
                or NotSupportedException
                or StepFailedException
                or HandlerActivationException
                or ResultNotRecordedException
                or SwallowedControlException
                or JobFailedException
                or JobResultMissingException
                or ChildGroupException
                or JobWaitTimeoutException
                or LedgerMismatchException
                or SignalWaitTimeoutException
                or SignalValueMissingException
                or InvalidDurableNameException
                or StepResultContractMismatchException
                or SignalValueContractMismatchException;

    /// <summary>
    /// The control-flow exception of <paramref name="attempt"/> that <paramref name="ex"/> carries inside it, or null: its
    /// inner exception at any depth, or for an aggregate one inside every exception it holds, so a real failure, or
    /// another attempt's control, beside a suspended branch stays a failure. An aggregate's list is asked before its
    /// <c>InnerException</c>, which is only the first of the list. An exception Acta threw is its own verdict and wraps
    /// nothing. <see cref="JobContext.WrappedControl"/> is the question an attempt asks.
    /// </summary>
    internal static JobControlException? WrappedControl(Exception ex, object attempt) =>
        ex is JobControlException ? null : Carried(ex, attempt);

    private static JobControlException? Carried(Exception? ex, object attempt) =>
        ex switch
        {
            JobControlException control => ReferenceEquals(control.Attempt, attempt) ? control : null,
            null or ActaException => null,
            // The first is asked once, so nested aggregates cost one walk and not two to their depth.
            AggregateException { InnerExceptions: { Count: > 0 } held } => held.Skip(1).All(e => Carried(e, attempt) is not null)
                ? Carried(held[0], attempt)
                : null,
            _ => Carried(ex.InnerException, attempt),
        };

    /// <summary>
    /// Whether <paramref name="exception"/> ends the job <paramref name="jobName"/> at once. A declared type thrown by an
    /// attempt whose token is cancelled is left to the retry budget: a lapsed lease or a timeout can surface as any
    /// exception, and that job is recoverable.
    /// </summary>
    public bool Matches(Exception exception, string jobName, bool attemptCancelled) =>
        IsBuiltIn(exception)
        || (!attemptCancelled && !NameSyntax.StartsWithSystemPrefix(jobName) && declared.Any(type => type.IsInstanceOfType(exception)));
}
