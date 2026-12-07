namespace Acta;

/// <summary>What removing a dynamic recurring schedule did.</summary>
/// <param name="Action">What the call did: applied, rejected (for a code-declared schedule), or not-found.</param>
/// <param name="Version">The schedule's version prior to removal, or the declared schedule's version when rejected; null when not found.</param>
/// <param name="Reason">Why the removal was refused when action is rejected; null otherwise.</param>
public sealed record RemoveScheduleResponse(ControlAction Action, long? Version, string? Reason = null) : IControlResponse;
