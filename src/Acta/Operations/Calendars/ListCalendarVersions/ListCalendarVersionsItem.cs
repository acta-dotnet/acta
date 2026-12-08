namespace Acta;

/// <summary>
/// One version of a calendar family in a page: its status, the hash of its content, when it was saved and last written, and when it was
/// published, null for a version that never was.
/// </summary>
public sealed class ListCalendarVersionsItem
{
    /// <summary>The version's number within its family, starting at 1.</summary>
    public long Version { get; init; }

    /// <summary>The version's status.</summary>
    public CalendarStatusCode Status { get; init; }

    /// <summary>A hash of the version's definition.</summary>
    public string ContentHash { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the version was published, in UTC; null when it has not been.</summary>
    public DateTime? PublishedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    public ListCalendarVersionsItem(
        long Version,
        CalendarStatusCode Status,
        string ContentHash,
        DateTime CreatedAtUtc,
        DateTime? PublishedAtUtc,
        DateTime ModifiedAtUtc
    )
    {
        this.Version = Version;
        this.Status = Status;
        this.ContentHash = ContentHash;
        this.CreatedAtUtc = CreatedAtUtc;
        this.PublishedAtUtc = PublishedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
    }
}
