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
}
