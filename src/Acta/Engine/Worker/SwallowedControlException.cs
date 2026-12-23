namespace Acta;

/// <summary>
/// A call on the job's context ended the attempt by throwing a control-flow exception (a wait, a sleep, or a control
/// verb), and the handler then returned normally or let out another exception that wraps it. A return needs no catch:
/// <c>Task.WhenAny</c> hands back a faulted task without throwing. Either way the attempt fails for good: the fault is
/// in the handler's code, which a retry runs again. The swallowed exception, or the one that wraps it, is the inner one.
/// </summary>
internal sealed class SwallowedControlException(JobControlException control, Exception? wrapper = null)
    : ActaException(
        wrapper is null
            ? $"The handler went on after {Describe(control)} ended the attempt by throwing a JobControlException. "
                + "Either a catch swallowed it, so let it through: catch (Exception ex) when (ex is not JobControlException). "
                + "Or the call's task was not awaited, as in a Task.WhenAny race, so await the call itself."
            : $"{wrapper.GetType().Name} wrapped the JobControlException that {Describe(control)} threw to end the attempt. "
                + "Let it through as it is: await the call instead of blocking on it, and filter the catch that wraps it: "
                + "catch (Exception ex) when (ex is not JobControlException).",
        wrapper ?? control
    )
{
    /// <summary>The failure text of a control-flow exception thrown in another attempt than the one it ended.</summary>
    internal static string OfAnotherAttempt(JobControlException control) =>
        $"A JobControlException that {Describe(control)} threw for another attempt was thrown in this one. It ends only "
        + "the attempt whose context threw it, so here it failed as any error does. Do not keep an exception, or a task "
        + "that failed with one, from one job for another.";

    private static string Describe(JobControlException control) =>
        control switch
        {
            SignalSuspendSignal { ChildName: { } child } => $"the wait for child '{child}'",
            SignalSuspendSignal { SignalName: var name } when name.StartsWith(RaiseChildLatch.NamePrefix, StringComparison.Ordinal) =>
                $"the wait for child {JobRef.Prefix}{name[RaiseChildLatch.NamePrefix.Length..]}",
            SignalSuspendSignal { SignalName: var name } => $"the wait for signal '{name}'",
            SuspendSignal => "a sleep",
            RescheduleJobException { ResumeAtUtc: not null } => "RescheduleUntilAsync",
            RescheduleJobException => "RescheduleAsync",
            HandlerFailException => "FailAsync",
            HandlerCancelException => "CancelAsync",
            HandlerPauseException => "PauseAsync",
            _ => control.GetType().Name,
        };
}
