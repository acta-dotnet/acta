namespace Acta;

/// <summary>
/// A place in the reclaim's walk of the in-flight rows, which follows <c>ix_jobs_state_worker_inflight</c>: the holding
/// worker, then the job. The default is before the first row.
/// </summary>
internal readonly record struct ReclaimCursor(int WorkerId, long JobId);
