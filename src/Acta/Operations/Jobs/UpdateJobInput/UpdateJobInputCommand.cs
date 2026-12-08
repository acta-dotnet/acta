namespace Acta;

/// <summary>The job whose stored input <c>Input</c> replaces, compare-and-set when <c>ExpectedVersion</c> is set.</summary>
internal sealed class UpdateJobInputCommand
{
    public readonly JobLookup Job;
    public readonly JobPayload Input;
    public readonly string? ReasonMessage;
    public readonly string? Actor;
    public readonly long? ExpectedVersion;

    public UpdateJobInputCommand(JobLookup Job, JobPayload Input, string? ReasonMessage, string? Actor, long? ExpectedVersion)
    {
        this.Job = Job;
        this.Input = Input;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
        this.ExpectedVersion = ExpectedVersion;
    }
}
