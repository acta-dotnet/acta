namespace Acta;

/// <summary>
/// Job definitions domain: operator policy overrides plus the definition detail/list reads. Reached
/// through <see cref="IActaOperations.Definitions"/>.
/// </summary>
public interface IDefinitions
{
    /// <summary>Apply <paramref name="overrides"/> to the definition named by <paramref name="jobNamespace"/> and <paramref name="jobName"/>, guarded by <paramref name="expectedVersion"/>. Missing is NotFound; a stale version is VersionConflict.</summary>
    Task<UpdateDefinitionOverridesResponse> UpdateOverridesAsync(
        string jobNamespace,
        string jobName,
        long expectedVersion,
        DefinitionPolicyOverrides overrides,
        string? reasonMessage = null,
        string? actor = null,
        CancellationToken ct = default
    );

    /// <summary>
    /// Retire the definition named by <paramref name="jobNamespace"/> and <paramref name="jobName"/>, guarded by
    /// <paramref name="expectedVersion"/>: it moves to <see cref="DefinitionStatusCode.Retired"/>, enqueue is rejected with
    /// <see cref="EnqueueRejectionReason.DefinitionRetired"/>, and before the call returns its parked jobs (Ready, Blocked,
    /// Suspended, Paused) are cancelled without their descendants, in passes that each commit. Until a worker's next heartbeat it
    /// can still start one no pass has reached. A running attempt finishes and lands Cancelled. A registration makes the definition
    /// Active again and leaves the jobs no pass reached. Missing is NotFound, a stale version VersionConflict, a retired one Applied.
    /// </summary>
    Task<RetireDefinitionResponse> RetireAsync(
        string jobNamespace,
        string jobName,
        long expectedVersion,
        string? reasonMessage = null,
        string? actor = null,
        CancellationToken ct = default
    );

    /// <summary>Read a single job definition's full detail by its natural key, or null when none matches.</summary>
    Task<GetDefinitionResponse?> GetAsync(string jobNamespace, string jobName, CancellationToken ct = default);

    /// <summary>
    /// Read how long a definition's executions took and waited to be claimed over a range and how many failed, per
    /// interval and as duration and wait histograms, or null when no definition matches. It counts the events the ledger still holds, so a range whose
    /// events retention has removed reads empty, and a definition that records failures only shows few successes. A
    /// range outside the query's bounds throws <see cref="InvalidQueryException"/>.
    /// </summary>
    Task<GetDefinitionPerformanceResponse?> GetPerformanceAsync(GetDefinitionPerformanceQuery query, CancellationToken ct = default);

    /// <summary>List job definitions ordered by namespace then name, optionally filtered by namespace and status.</summary>
    Task<ListDefinitionsResponse> ListAsync(ListDefinitionsQuery query, CancellationToken ct = default);

    /// <summary>
    /// The input contract of a deployed job, as its deploy stored it with the definition: one database read, so a host
    /// without the job's code (an enqueue-only dashboard pointed at a shared ledger) answers it too. Returns null when no
    /// definition of that name is stored in the namespace, so callers degrade quietly. The key is trimmed and folded to
    /// lowercase as every name is, and one that is no name throws <see cref="InvalidQueryException"/>.
    /// </summary>
    Task<GetDefinitionInputTemplateResponse?> GetInputTemplateAsync(string jobNamespace, string jobName, CancellationToken ct = default);
}
