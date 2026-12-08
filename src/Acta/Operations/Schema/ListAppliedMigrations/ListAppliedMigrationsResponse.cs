namespace Acta;

/// <summary>Every migration the history records, by the file stem it was recorded under.</summary>
internal readonly struct ListAppliedMigrationsResponse
{
    public IReadOnlySet<string> Names { get; init; }

    public ListAppliedMigrationsResponse(IReadOnlySet<string> Names)
    {
        this.Names = Names;
    }
}
