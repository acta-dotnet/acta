namespace Acta;

/// <summary>An operator's raise of a named user signal on a job; <see cref="JobPayload.None"/> raises presence only.</summary>
internal sealed class RaiseJobSignalCommand
{
    public readonly JobLookup Job;
    public readonly string Name;
    public readonly JobPayload Value;
    public readonly string? Actor;

    public RaiseJobSignalCommand(JobLookup Job, string Name, JobPayload Value, string? Actor)
    {
        this.Job = Job;
        this.Name = Name;
        this.Value = Value;
        this.Actor = Actor;
    }
}
