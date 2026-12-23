namespace Acta;

/// <summary>
/// Base for the non-error control-flow signals a handler raises to steer its own job: the host catches the base type and
/// turns the concrete signal into the job's next state (re-armed, suspended, failed, cancelled, paused) without charging
/// the failure budget or recording an unhandled exception, and records <see cref="ReasonMessage"/> on the job's event.
/// Let it through a catch: a handler that swallows it and returns normally fails at once, with no retry. Only Acta derives
/// from it, and only the <see cref="JobContext"/> control calls throw its public members: <see cref="RescheduleJobException"/>,
/// <see cref="HandlerFailException"/>, <see cref="HandlerCancelException"/> and <see cref="HandlerPauseException"/>.
/// </summary>
public abstract class JobControlException : ActaException
{
    private protected JobControlException(string? reasonMessage)
        : base(reasonMessage) => ReasonMessage = reasonMessage;

    /// <summary>Operator-readable reason, or <c>null</c> when none was given.</summary>
    public string? ReasonMessage { get; }

    /// <summary>
    /// The mark of the attempt whose context threw this, by which an attempt tells its own control-flow exceptions from
    /// one another attempt threw. A mark and not the context, which an exception kept past its attempt would keep alive.
    /// </summary>
    internal object? Attempt { get; set; }
}
