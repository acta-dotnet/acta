namespace Acta.AspNetCore;

/// <summary>
/// Body of the override update: the version the operator last read, and the whole set of overrides, which replaces the stored one.
/// </summary>
internal sealed class UpdateDefinitionOverridesRequest : IControlRequest
{
    /// <summary>
    /// The version as the caller last read it; when the row has another version the call answers
    /// version-conflict and changes nothing.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    /// <summary>
    /// The whole set of overrides to store, every member present: null clears that override, and a body that
    /// leaves a member out answers 400.
    /// </summary>
    public DefinitionPolicyOverrides? Overrides { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public UpdateDefinitionOverridesRequest(
        long? ExpectedVersion = null,
        DefinitionPolicyOverrides? Overrides = null,
        string? ReasonMessage = null
    )
    {
        this.ExpectedVersion = ExpectedVersion;
        this.Overrides = Overrides;
        this.ReasonMessage = ReasonMessage;
    }
}
