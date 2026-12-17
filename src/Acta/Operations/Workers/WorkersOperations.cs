namespace Acta;

/// <summary>The Workers operations: <see cref="IWorkers"/> for applications, plus the engine's calls.</summary>
internal sealed class WorkersOperations(
    GetWorkerHandler getWorker,
    ListWorkersHandler listWorkers,
    StartWorkerHandler startWorker,
    StopWorkerHandler stopWorker,
    ExtendWorkerLeasesHandler extendWorkerLeases,
    ExtendJobLeaseHandler extendJobLease,
    MarkDeadWorkersHandler markDeadWorkers,
    ReleaseGoneWorkersHandler releaseGoneWorkers
) : IWorkers
{
    public Task<GetWorkerResponse?> GetAsync(WorkerRef workerRef, CancellationToken ct = default) =>
        getWorker.HandleAsync(new GetWorkerQuery(workerRef), ct);

    public Task<ListWorkersResponse> ListAsync(ListWorkersQuery? query = null, CancellationToken ct = default) =>
        listWorkers.HandleAsync(query ?? new ListWorkersQuery(), ct);

    /// <summary>
    /// Single bootstrap round trip: reads the namespace and, when this process's version may run there, appends a fresh
    /// <c>workers</c> row for it and records a <c>worker.started</c> event. Null when the namespace is absent; a null
    /// worker id when the namespace has a recorded deployment and this version has none. The worker id is the owner
    /// stamp on every claim / lease / execution write.
    /// </summary>
    internal Task<StartWorkerResponse?> StartWorkerAsync(StartWorkerCommand command, CancellationToken ct) =>
        startWorker.HandleAsync(command, ct);

    /// <summary>
    /// Clean-shutdown counterpart to start: flips this process's <c>workers</c> row from
    /// Active/Draining to Stopped and records a <c>worker.stopped</c> event. A no-op when the worker
    /// is already terminal (a hard kill leaves the row Active for the dead sweep to reap).
    /// </summary>
    internal Task StopWorkerAsync(int namespaceId, int workerId, CancellationToken ct) =>
        stopWorker.HandleAsync(new StopWorkerCommand(namespaceId, workerId), ct);

    /// <summary>
    /// Heartbeat lease refresh for one worker: stamps <c>workers.last_seen_at_utc</c> and pushes forward by one TTL
    /// window each lock hold whose token still holds its key and the lease of each held execution the worker still
    /// leases. Answers the renewed holds and those executions, each flagged renewed or skipped because another
    /// transaction held the row; a hold or held execution not answered is gone, and a leased row nothing holds lapses.
    /// Also answers the namespace's newest <c>definitions.modified_at_utc</c>, and never bumps <c>jobs_state.version</c>. With a
    /// recovery interval it takes the namespace's due pass, moving it one interval on, and skips a namespace row held elsewhere.
    /// </summary>
    internal Task<ExtendWorkerLeasesResponse> ExtendWorkerLeasesAsync(ExtendWorkerLeasesCommand command, CancellationToken ct) =>
        extendWorkerLeases.HandleAsync(command, ct);

    /// <summary>
    /// Renews one held execution, waiting for its row where <see cref="ExtendWorkerLeasesAsync"/> skips a row another
    /// transaction holds. Renewed when the worker still leases the row at that execution.
    /// </summary>
    internal Task<ExtendJobLeaseResponse> ExtendJobLeaseAsync(ExtendJobLeaseCommand command, CancellationToken ct) =>
        extendJobLease.HandleAsync(command, ct);

    /// <summary>
    /// Dead-worker sweep across all namespaces: flips Active and Draining <c>workers</c> rows whose own
    /// <c>expires_at_utc</c> lies more than <paramref name="pastExpirySeconds"/> back to Dead, skipping rows another
    /// sweep holds, and emits one <c>worker.died</c> event per reaped worker. The count marked is diagnostic.
    /// </summary>
    internal Task<MarkDeadWorkersResponse> MarkDeadWorkersAsync(int pastExpirySeconds, CancellationToken ct) =>
        markDeadWorkers.HandleAsync(new MarkDeadWorkersCommand(pastExpirySeconds), ct);

    /// <summary>
    /// Releases workers whose process is known to be gone: each still Active or Draining turns Dead with a
    /// <c>worker.died</c> event, and the leases of the jobs they execute, with those jobs' lock holds and concurrency
    /// slots, lapse at once, so the next recovery pass reclaims the jobs instead of waiting out the lease. A rate
    /// meter's rows are left alone.
    /// </summary>
    internal Task ReleaseGoneWorkersAsync(int[] workerIds, CancellationToken ct) =>
        releaseGoneWorkers.HandleAsync(new ReleaseGoneWorkersCommand(workerIds), ct);
}
