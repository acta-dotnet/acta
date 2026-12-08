namespace Acta.AspNetCore;

/// <summary>Body of the definition's retire: the version the operator last read, and an optional reason.</summary>
internal sealed class RetireDefinitionRequest : IControlRequest
{
    /// <summary>
    /// The version as the caller last read it; when the row has another version the call answers
    /// version-conflict and changes nothing.
    /// </summary>
    public long? ExpectedVersion { get; init; }

    /// <summary>Why the operator made this call, recorded on the event the call writes.</summary>
    public string? ReasonMessage { get; init; }

    public RetireDefinitionRequest(long? ExpectedVersion = null, string? ReasonMessage = null)
    {
        this.ExpectedVersion = ExpectedVersion;
        this.ReasonMessage = ReasonMessage;
    }
}
