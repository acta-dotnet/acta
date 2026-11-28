using System.Globalization;
using System.Text;

namespace Acta;

/// <summary>
/// What the <c>sys.alerts</c> projector has consumed in one namespace: its cursor, and the poison events it skipped
/// and has not dispositioned. Without a slot no projector runs there, so nothing is owed and the floor is the
/// retention cutoff itself.
/// </summary>
internal sealed record GetAlertFloorResponse(bool SlotFound, AlertsCursor Cursor, IReadOnlyList<PoisonAlertEvent> Poison)
{
    /// <summary>
    /// The oldest stamp the projector still owes: its cursor's, or an undispositioned skip's when that is older.
    /// <paramref name="cutoffUtc"/> when the namespace has no projector.
    /// </summary>
    public DateTime Floor(DateTime cutoffUtc)
    {
        if (!SlotFound)
        {
            return cutoffUtc;
        }

        var ticks = Cursor.Ticks;
        foreach (var skip in Poison)
        {
            ticks = Math.Min(ticks, skip.Ticks);
        }
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <summary>The skipped events as the JSON array the replay read consumes, or null when there are none.</summary>
    public string? PoisonJson()
    {
        if (Poison.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder("[");
        for (var i = 0; i < Poison.Count; i++)
        {
            text.Append(
                CultureInfo.InvariantCulture,
                $"{(i > 0 ? "," : "")}{{\"event_id\":{Poison[i].EventId},\"job_id\":{Poison[i].JobId}}}"
            );
        }
        return text.Append(']').ToString();
    }
}
