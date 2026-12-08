namespace Acta;

/// <summary>An operator's clear of a named user signal from a finished job or a permanent job between firings.</summary>
internal sealed class ClearJobSignalCommand
{
    public readonly JobLookup Job;
    public readonly string Name;
    public readonly string? Actor;

    public ClearJobSignalCommand(JobLookup Job, string Name, string? Actor)
    {
        this.Job = Job;
        this.Name = Name;
        this.Actor = Actor;
    }
}
