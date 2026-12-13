namespace Acta;

/// <summary>
/// A calendar finds nothing to answer as far as it looks: its exclusions or its operands leave it closed. A schedule
/// or a preview reports it with the calendar's name; a union passes over a closed operand and answers from the rest.
/// </summary>
internal sealed class CalendarClosedException(string message) : ActaException(message);
