using System.Data.Common;

namespace Acta;

/// <summary>The namespace whose stored schedule cursors to read, inside <see cref="Transaction"/> when a deploy owns one.</summary>
internal sealed class ListScheduleStatesQuery
{
    public readonly int NamespaceId;
    public readonly DbTransaction? Transaction;

    public ListScheduleStatesQuery(int NamespaceId, DbTransaction? Transaction = null)
    {
        this.NamespaceId = NamespaceId;
        this.Transaction = Transaction;
    }
}
