namespace Acta;

/// <summary>
/// Declares a named recurring schedule on a <c>[Job]</c> handler. Several may decorate one handler; each becomes a
/// <c>schedules</c> row with its own cursor. Under the default <see cref="ScheduledDelivery.PerOccurrence"/> delivery
/// each admitted occurrence is a fresh occurrence job with its own retries and retention; under opt-in
/// <see cref="ScheduledDelivery.Permanent"/> the engine admits one firing of the definition's single permanent job at a
/// time. In either mode, a handler reads <see cref="JobContext.TriggeringSchedules"/> to see which schedule(s) fired it.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class ScheduleAttribute : Attribute
{
    /// <summary>Declares a schedule whose occurrences come from an expression.</summary>
    /// <param name="name">Operator-stable schedule name, unique within the definition.</param>
    /// <param name="expression">Cron (Cronos; 6 fields for seconds), an ISO 8601 duration of days or less ("PT5M", "P1D"), or a plain one ("5m", "1h").</param>
    public ScheduleAttribute(string name, string expression)
    {
        Name = name;
        Expression = expression;
    }

    /// <summary>Declares a schedule whose occurrences come from the calendar named by <see cref="Calendar"/>.</summary>
    /// <param name="name">Operator-stable schedule name, unique within the definition.</param>
    public ScheduleAttribute(string name)
    {
        Name = name;
    }

    /// <summary>
    /// Operator-stable schedule name, unique within the definition.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Cron expression or ISO 8601 duration. Stored verbatim as <c>schedules.expression</c>. Null for a schedule whose
    /// occurrences come from a <see cref="Calendar"/>.
    /// </summary>
    public string? Expression { get; }

    /// <summary>
    /// The name of the calendar whose occurrences this schedule fires, in place of an expression; dotted kebab-case.
    /// Declared with the name-only constructor; an expression and a calendar together are a build error. The name is
    /// found afresh at every evaluation: the published version of the family of that name in the namespace's calendar
    /// catalog, else in the shared catalog in <c>sys</c>; the schedule stores only the name. A deploy whose schedule
    /// names a calendar with no published version fails and writes nothing.
    /// </summary>
    public string? Calendar { get; init; }

    /// <summary>
    /// The name of the availability calendar this schedule observes, whatever its occurrence source: an expression or a
    /// <see cref="Calendar"/>; dotted kebab-case. Null = none. The name is found the way <see cref="Calendar"/> is, among
    /// the catalog's availability calendars.
    /// </summary>
    public string? Availability { get; init; }

    /// <summary>
    /// The first instant an occurrence may fall on, in UTC written with a <c>Z</c>, <c>yyyy-MM-ddTHH:mm:ssZ</c>, e.g.
    /// <c>"2027-01-01T00:00:00Z"</c>. Null = no lower bound. An interval schedule with a start steps on the start's grid.
    /// </summary>
    public string? StartAtUtc { get; init; }

    /// <summary>
    /// The instant from which no occurrence falls, written like <see cref="StartAtUtc"/>; exclusive. Null = no upper
    /// bound. The bound is on the occurrence's own time, not on when it runs: an occurrence before the end stays eligible
    /// for catch-up under the misfire and expiry policies even when it is processed after the end. When both are given
    /// the start is earlier than the end; anything else is a build error (ACTA0129).
    /// </summary>
    public string? EndBeforeUtc { get; init; }

    /// <summary>
    /// Dev-authored explanation persisted on the schedule row's <c>description</c> column. Null = none.
    /// Distinct from the operator-written note (<c>ISchedules.PauseAsync</c>/<c>ResumeAsync</c>), which
    /// catalog re-sync never touches.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// IANA time-zone id (e.g. <c>"Europe/Ljubljana"</c>) or <c>"UTC"</c>; Windows ids and <c>"localtime"</c> are
    /// refused. Defaults to <c>"UTC"</c>; null or whitespace also normalizes to <c>"UTC"</c>. An interval on its own
    /// ignores it; one held to an availability calendar reads the calendar's windows in it.
    /// </summary>
    public string? TimeZoneId { get; init; } = "UTC";

    /// <summary>
    /// Environment names this schedule is active in (e.g. <c>"production"</c>). Empty or null means all
    /// environments.
    /// </summary>
    public string[]? Environments { get; init; }

    /// <summary>
    /// Behavior when occurrences were missed during downtime, or held back by a full schedule under
    /// <see cref="FullBehavior"/> <c>Wait</c>: <c>CatchUpOnce</c> (the default) fires once for all of them, <c>Skip</c>
    /// skips them, except the latest when it is less than a minute overdue, <c>CatchUpLatest</c> fires once for the
    /// latest, however late, and <c>CatchUpAll</c> fires each in order.
    /// </summary>
    public MisfireStrategy MisfireStrategy { get; init; } = MisfireStrategy.CatchUpOnce;

    /// <summary>
    /// How many admitted occurrences of this schedule may be unsettled at once; opt-in Permanent definitions allow
    /// only 1, the permanent job.
    /// </summary>
    public int MaxOutstanding { get; init; } = 1;

    /// <summary>
    /// What an occurrence does when the schedule is at <see cref="MaxOutstanding"/>: <c>Wait</c> keeps it undecided
    /// until a settlement frees capacity, when <see cref="MisfireStrategy"/> decides the held-back occurrences
    /// (<c>CatchUpAll</c> keeps every one); <c>Skip</c> passes over it, audited, and moves on. A Permanent definition's
    /// schedule always waits, whatever is set here.
    /// </summary>
    public ScheduleFullBehavior FullBehavior { get; init; } = ScheduleFullBehavior.Wait;

    /// <summary>
    /// The age an occurrence may reach past its instant before it expires unadmitted, in Acta duration syntax, e.g.
    /// <c>"1h"</c> or <c>"PT1H"</c>. Null = never. Set together with <see cref="ExpireAction"/>; one without the other is
    /// a build error.
    /// </summary>
    public string? ExpireAfter { get; init; }

    /// <summary>
    /// What an occurrence older than <see cref="ExpireAfter"/> does when it is evaluated: <c>Continue</c> skips it,
    /// audited, and moves on; <c>Pause</c> skips it, audited, and pauses the schedule until an operator resumes it.
    /// Default <c>Unspecified</c>, no expiry.
    /// </summary>
    public ScheduleExpireAction ExpireAction { get; init; }
}
