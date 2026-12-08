namespace Acta;

/// <summary>The definition an operator retires, guarded by the version they last read.</summary>
internal sealed class RetireDefinitionCommand
{
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly long ExpectedVersion;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public RetireDefinitionCommand(string JobNamespace, string JobName, long ExpectedVersion, string? ReasonMessage, string? Actor)
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.ExpectedVersion = ExpectedVersion;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
