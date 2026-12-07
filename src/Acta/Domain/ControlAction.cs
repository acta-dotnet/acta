using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// What a control did: applied; already-in-state, when the target was already as asked; rejected, when the target's state refuses the
/// call; version-conflict, when the expected version is stale; not-found; or accepted, when the work is stored for the next pass to apply.
/// </summary>
/// <remarks>The converter is on the type, so any serializer writes the kebab names, as the API and every code family do.</remarks>
[JsonConverter(typeof(JsonStringEnumConverter<ControlAction>))]
public enum ControlAction : byte
{
    /// <summary>Uninitialized control outcome.</summary>
    [JsonStringEnumMemberName("unspecified")]
    Unspecified = 0,

    /// <summary>The transition was applied.</summary>
    [JsonStringEnumMemberName("applied")]
    Applied = 1,

    /// <summary>No target matched the lookup.</summary>
    [JsonStringEnumMemberName("not-found")]
    NotFound = 2,

    /// <summary>The target's current state did not permit the transition, so nothing was written.</summary>
    [JsonStringEnumMemberName("rejected")]
    Rejected = 3,

    /// <summary>The command was accepted and durably parked; the applying pass performs the transition on its next run. Used by verbs that stage work instead of transitioning state directly (the <see cref="IOutbox"/> controls).</summary>
    [JsonStringEnumMemberName("accepted")]
    Accepted = 4,

    /// <summary>A non-null expectedVersion did not match the target, so nothing was written; <c>Version</c> is the current version.</summary>
    [JsonStringEnumMemberName("version-conflict")]
    VersionConflict = 5,

    /// <summary>The target was already in the requested state, so no row changed; a response that carries <c>Version</c> holds the current one. Answered by the tenant and namespace suspend and resume verbs, a pause of a paused job, a cancel of a cancelled job, a calendar draft equal to its family's latest version, a publication of the current calendar version, a signal raised again with the value it holds, and a registration of a tenant that was there.</summary>
    [JsonStringEnumMemberName("already-in-state")]
    AlreadyInState = 6,
}
