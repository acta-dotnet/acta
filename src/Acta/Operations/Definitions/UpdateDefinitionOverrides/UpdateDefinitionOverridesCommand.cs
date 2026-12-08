namespace Acta;

/// <summary>An operator's override set for one definition, guarded by the version they last read.</summary>
internal sealed class UpdateDefinitionOverridesCommand
{
    public readonly string JobNamespace;
    public readonly string JobName;
    public readonly long ExpectedVersion;
    public readonly DefinitionPolicyOverrides Overrides;
    public readonly string? ReasonMessage;
    public readonly string? Actor;

    public UpdateDefinitionOverridesCommand(
        string JobNamespace,
        string JobName,
        long ExpectedVersion,
        DefinitionPolicyOverrides Overrides,
        string? ReasonMessage,
        string? Actor
    )
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.ExpectedVersion = ExpectedVersion;
        this.Overrides = Overrides;
        this.ReasonMessage = ReasonMessage;
        this.Actor = Actor;
    }
}
