using System.Data.Common;

namespace Acta;

/// <summary>
/// The version of one family to read, by the namespace's id, inside <see cref="Transaction"/> when a deploy owns
/// one.
/// </summary>
internal sealed class GetCalendarVersionQuery
{
    public readonly int NamespaceId;
    public readonly string CalendarName;
    public readonly int Version;
    public readonly DbTransaction? Transaction;

    public GetCalendarVersionQuery(int NamespaceId, string CalendarName, int Version, DbTransaction? Transaction = null)
    {
        this.NamespaceId = NamespaceId;
        this.CalendarName = CalendarName;
        this.Version = Version;
        this.Transaction = Transaction;
    }
}
