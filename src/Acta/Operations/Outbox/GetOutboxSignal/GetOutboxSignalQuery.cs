namespace Acta;

/// <summary>The slot job and the command name whose pending row to read.</summary>
internal sealed class GetOutboxSignalQuery
{
    public readonly long JobId;
    public readonly string Name;

    public GetOutboxSignalQuery(long JobId, string Name)
    {
        this.JobId = JobId;
        this.Name = Name;
    }
}
