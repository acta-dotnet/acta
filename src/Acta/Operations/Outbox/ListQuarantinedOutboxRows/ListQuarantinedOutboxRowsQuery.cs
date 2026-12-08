namespace Acta;

/// <summary>
/// A keyset page request over the Quarantined rows, ordered by <c>job_ref</c> - the one portable
/// unique order across the three source encodings. <see cref="AfterJobRef"/> is the last id of
/// the previous page, or null for the first page.
/// </summary>
internal sealed class ListQuarantinedOutboxRowsQuery
{
    public readonly int PageSize;
    public readonly Guid? AfterJobRef;

    public ListQuarantinedOutboxRowsQuery(int PageSize, Guid? AfterJobRef)
    {
        this.PageSize = PageSize;
        this.AfterJobRef = AfterJobRef;
    }
}
