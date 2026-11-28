using System.Globalization;

namespace Acta;

/// <summary>
/// An event the <c>sys.alerts</c> projector skipped as poison, recorded on its slot as the variable
/// <c>alerts-skip-{EventId}</c> whose durable record names the job and event position. Until replay disposes of it,
/// retention keeps the event and its job past the alert floor, and an explicit purge of the job is refused.
/// </summary>
internal readonly record struct PoisonAlertEvent(long EventId, long JobId, long Ticks, long ExecutionNumber)
{
    /// <summary>The variable-name prefix of a skip record; the event id follows it in invariant digits.</summary>
    public const string VariablePrefix = "alerts-skip-";

    private const string JobField = ";jobId=";
    private const string TicksField = ";ticks=";
    private const string ExecutionField = ";executionNumber=";

    /// <summary>The variable that records this skip.</summary>
    public string VariableName => VariablePrefix + EventId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The durable record an operator reads: where, which event and job, why, and the exception's detail.</summary>
    public string Record(string jobNamespace, string reason, string exceptionName, string detail) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"namespace={jobNamespace};eventId={EventId}{JobField}{JobId}{TicksField}{Ticks}{ExecutionField}{ExecutionNumber};reason={reason};exception={exceptionName};detail={detail}"
        );

    /// <summary>
    /// The skip a variable records, or null when its name or position is unreadable. A record without an execution
    /// number reads as execution 0, which puts the skip no later than it lies.
    /// </summary>
    public static PoisonAlertEvent? Parse(string variableName, string? record)
    {
        if (
            !variableName.StartsWith(VariablePrefix, StringComparison.Ordinal)
            || !long.TryParse(variableName.AsSpan(VariablePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var eventId)
        )
        {
            return null;
        }

        if (!ReadField(record, JobField, out var jobId) || !ReadField(record, TicksField, out var ticks) || ticks > DateTime.MaxValue.Ticks)
        {
            return null;
        }

        return new PoisonAlertEvent(
            eventId,
            jobId,
            ticks,
            ReadField(record, ExecutionField, out var executionNumber) ? executionNumber : 0
        );
    }

    // A field is read from the positions only, which come before the free text from the reason on: an exception's or a
    // detail's text could otherwise pass for a field an older record does not carry.
    private static bool ReadField(string? record, string field, out long value)
    {
        value = 0;
        if (record is null)
        {
            return false;
        }

        var reason = record.IndexOf(";reason=", StringComparison.Ordinal);
        var positions = record.AsSpan(0, reason < 0 ? record.Length : reason);
        var at = positions.IndexOf(field, StringComparison.Ordinal);
        if (at < 0)
        {
            return false;
        }

        var digits = positions[(at + field.Length)..];
        var end = digits.IndexOf(';');
        return long.TryParse(end < 0 ? digits : digits[..end], NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
