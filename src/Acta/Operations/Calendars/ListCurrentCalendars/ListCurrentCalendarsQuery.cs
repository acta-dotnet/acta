using System.Data.Common;

namespace Acta;

/// <summary>The namespace whose current calendars to read, inside <see cref="Transaction"/> when a deploy owns one.</summary>
internal sealed class ListCurrentCalendarsQuery
{
    public readonly int NamespaceId;
    public readonly DbTransaction? Transaction;

    public ListCurrentCalendarsQuery(int NamespaceId, DbTransaction? Transaction = null)
    {
        this.NamespaceId = NamespaceId;
        this.Transaction = Transaction;
    }
}
