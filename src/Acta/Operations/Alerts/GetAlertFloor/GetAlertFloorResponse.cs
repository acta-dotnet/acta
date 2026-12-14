using System.Globalization;
using System.Text;

namespace Acta;

/// <summary>
/// What the <c>sys.alerts</c> projector has consumed in one namespace: its cursor, and the poison events it skipped
/// and has not dispositioned. Without a slot no projector runs there, so nothing is owed and the floor is the
/// retention cutoff itself.
/// </summary>
internal sealed class GetAlertFloorResponse
{
    public readonly bool SlotFound;
    public readonly AlertsCursor Cursor;
    public readonly IReadOnlyList<PoisonAlertEvent> Poison;

    public GetAlertFloorResponse(bool SlotFound, AlertsCursor Cursor, IReadOnlyList<PoisonAlertEvent> Poison)
    {
        this.SlotFound = SlotFound;
        this.Cursor = Cursor;
        this.Poison = Poison;
    }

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

        var floor = Cursor.CreatedAtUtc;
        foreach (var skip in Poison)
        {
            floor = skip.CreatedAtUtc < floor ? skip.CreatedAtUtc : floor;
        }
        return floor;
    }

    /// <summary>
    /// The projector's cursor instant without dragging it back to undispositioned poison skips, so unrelated expired
    /// rows still purge while poison jobs are protected individually. <paramref name="cutoffUtc"/> when no projector runs.
    /// </summary>
    public DateTime CursorFloor(DateTime cutoffUtc) => SlotFound ? Cursor.CreatedAtUtc : cutoffUtc;

    /// <summary>
    /// Distinct job ids owned by undispositioned poison skips as a JSON array of <c>{"job_id":...}</c> objects for
    /// retention's protected-job exclusion, or null when no skip is held.
    /// </summary>
    public string? ProtectedJobIdsJson()
    {
        if (Poison.Count == 0)
        {
            return null;
        }

        var seen = new HashSet<long>();
        var text = new StringBuilder("[");
        var written = 0;
        for (var i = 0; i < Poison.Count; i++)
        {
            var jobId = Poison[i].JobId;
            if (!seen.Add(jobId))
            {
                continue;
            }

            text.Append(CultureInfo.InvariantCulture, $"{(written++ > 0 ? "," : "")}{{\"job_id\":{jobId}}}");
        }
        return text.Append(']').ToString();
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
