namespace Acta;

/// <summary>The namespace's persisted per-schedule cursors.</summary>
internal sealed class ListScheduleStatesResponse
{
    public IReadOnlyList<StoredScheduleState> States { get; init; }

    public ListScheduleStatesResponse(IReadOnlyList<StoredScheduleState> States)
    {
        this.States = States;
    }
}
