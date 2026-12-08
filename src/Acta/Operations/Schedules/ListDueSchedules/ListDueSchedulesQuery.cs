namespace Acta;

/// <summary>
/// The admitter's read: every member schedule of each slot that has a schedule due for evaluation at
/// <see cref="NowUtc"/>, at most <see cref="Take"/> due schedules per pass.
/// </summary>
internal sealed class ListDueSchedulesQuery
{
    public readonly int NamespaceId;
    public readonly DateTime NowUtc;
    public readonly int Take;

    public ListDueSchedulesQuery(int NamespaceId, DateTime NowUtc, int Take)
    {
        this.NamespaceId = NamespaceId;
        this.NowUtc = NowUtc;
        this.Take = Take;
    }
}
