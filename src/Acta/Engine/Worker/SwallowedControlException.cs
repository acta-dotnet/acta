namespace Acta;

/// <summary>
/// A handler returned normally after a call on its context ended the attempt by throwing a control-flow exception: a
/// wait, a sleep, or a control verb. No catch need be involved: <c>Task.WhenAny</c> hands back a faulted task without
/// throwing. The code after the call ran as if it had returned, so the attempt fails for good, since a retry would do the
/// same. The swallowed exception is the inner one.
/// </summary>
internal sealed class SwallowedControlException(JobControlException control)
    : ActaException(
        $"The handler went on after {Describe(control)} ended the attempt by throwing a JobControlException. "
            + "Either a catch swallowed it, so let it through: catch (Exception ex) when (ex is not JobControlException). "
            + "Or the call's task was not awaited, as in a Task.WhenAny race, so await the call itself.",
        control
    )
{
    private static string Describe(JobControlException control) =>
        control switch
        {
            SignalSuspendSignal { ChildName: { } child } => $"the wait for child '{child}'",
            SignalSuspendSignal { SignalName: var name } when name.StartsWith(RaiseChildLatch.NamePrefix, StringComparison.Ordinal) =>
                $"the wait for child {JobRef.Prefix}{name[RaiseChildLatch.NamePrefix.Length..]}",
            SignalSuspendSignal { SignalName: var name } => $"the wait for signal '{name}'",
            SuspendSignal => "a sleep",
            RescheduleJobException => "RescheduleAsync",
            HandlerFailException => "FailAsync",
            HandlerCancelException => "CancelAsync",
            HandlerPauseException => "PauseAsync",
            _ => control.GetType().Name,
        };
}
