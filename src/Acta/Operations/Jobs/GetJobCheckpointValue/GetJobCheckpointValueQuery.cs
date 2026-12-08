namespace Acta;

/// <summary>The job whose checkpoint to read, and the checkpoint's kind and name as the checkpoint list shows them.</summary>
internal sealed class GetJobCheckpointValueQuery
{
    public readonly JobLookup Job;
    public readonly CheckpointKindCode Kind;
    public readonly string Name;

    public GetJobCheckpointValueQuery(JobLookup Job, CheckpointKindCode Kind, string Name)
    {
        this.Job = Job;
        this.Kind = Kind;
        this.Name = Name;
    }
}
