namespace Acta;

/// <summary>
/// Whether the catalog's outbox table exists as a table and holds every required outbox index (and lock-escalation
/// setting on SQL Server). Another kind of object with that name does not count.
/// </summary>
internal readonly struct GetOutboxTableResponse
{
    public readonly bool Exists;
    public readonly bool IsComplete;

    public GetOutboxTableResponse(bool Exists, bool IsComplete)
    {
        this.Exists = Exists;
        this.IsComplete = IsComplete;
    }
}
