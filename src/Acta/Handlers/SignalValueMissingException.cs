namespace Acta;

/// <summary>
/// Thrown by <c>SignalWaitOutcome&lt;T&gt;.ValueOrThrow()</c> when a bounded signal wait received a
/// presence-only raise (or a payload decoding to null) with no value. Read an optional value with
/// <c>TryGetValue</c> or call <c>ThrowIfTimedOut</c> instead. Left uncaught it fails the job at once,
/// since a replay reads the same checkpoint.
/// </summary>
public sealed class SignalValueMissingException(string signalName)
    : ActaException($"Signal '{signalName}' was received with no value. Read an optional value with TryGetValue or check ThrowIfTimedOut.")
{
    /// <summary>The signal that carried no value.</summary>
    public string SignalName { get; } = signalName;
}
