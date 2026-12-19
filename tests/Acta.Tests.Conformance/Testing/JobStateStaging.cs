using Xunit;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Raw staging of a job's durable <c>jobs_state</c> row for specs that need a status the public API cannot
/// reach directly (an in-flight job, a terminal one). Writes the lease alongside the status the way a
/// claim does, which <c>ck_jobs_state_status_lease</c> and <c>ck_jobs_state_inflight_leased</c> require:
/// exactly the in-flight statuses carry a lease.
/// </summary>
internal static class JobStateStaging
{
    // No worker row ever gets this id, so no live worker's lease renewal reaches a staged row and pushes its
    // lease past a reclaim the spec is waiting for. Nothing references workers by key, so no row is needed.
    public const int StagedWorkerId = int.MaxValue;

    public static Task SetStatusAsync(IDbSession db, long jobId, byte statusCode, CancellationToken ct) =>
        statusCode is (byte)JobStatus.Executing
            ? db.ExecuteRawAsync(
                "UPDATE {schema}.jobs_state SET job_status_code = @p_status, leased_by_worker_id = @p_worker, lease_expires_at_utc = @p_expires "
                    + "WHERE job_id = @p_id",
                ct,
                ("@p_status", statusCode),
                ("@p_worker", StagedWorkerId),
                ("@p_expires", DateTime.UtcNow.AddMinutes(5)),
                ("@p_id", jobId)
            )
            : db.ExecuteRawAsync(
                "UPDATE {schema}.jobs_state SET job_status_code = @p_status, leased_by_worker_id = NULL, lease_expires_at_utc = NULL "
                    + "WHERE job_id = @p_id",
                ct,
                ("@p_status", statusCode),
                ("@p_id", jobId)
            );

    public static Task SetStatusAsync(IDbSession db, long jobId, JobStatus status, CancellationToken ct) =>
        SetStatusAsync(db, jobId, (byte)status, ct);

    /// <summary>The job's position in its lane.</summary>
    public static async Task<long> LanePositionAsync(IDbSession db, long jobId, CancellationToken ct) =>
        Assert.NotNull(Assert.Single(await db.From<JobStateEntity>().Where(r => r.Id == jobId).ToListAsync(ct)).LanePosition);

    /// <summary>Gives two members of one lane each other's position, as a database whose ids follow no commit order may leave them.</summary>
    public static async Task SwapLanePositionsAsync(IDbSession db, long a, long b, CancellationToken ct)
    {
        var (atA, atB) = (await LanePositionAsync(db, a, ct), await LanePositionAsync(db, b, ct));
        // By way of a position no member has: ux_jobs_state_lane_position refuses two members at one, even between statements.
        await db.From<JobStateEntity>().Where(r => r.Id == a).UpdateOnlyAsync(() => new JobStateEntity { LanePosition = -atA }, ct);
        await db.From<JobStateEntity>().Where(r => r.Id == b).UpdateOnlyAsync(() => new JobStateEntity { LanePosition = atA }, ct);
        await db.From<JobStateEntity>().Where(r => r.Id == a).UpdateOnlyAsync(() => new JobStateEntity { LanePosition = atB }, ct);
    }

    /// <summary>Records <paramref name="jobId"/> at <paramref name="recording"/>, the level its definition snapshots at enqueue.</summary>
    public static Task SetEventRecordingAsync(IDbSession db, long jobId, EventRecording recording, CancellationToken ct) =>
        db.ExecuteRawAsync(
            "UPDATE {schema}.jobs SET event_recording_code = @p_level WHERE job_id = @p_id",
            ct,
            ("@p_level", (byte)recording),
            ("@p_id", jobId)
        );

    /// <summary>
    /// Applies <paramref name="set"/> to the jobs_state rows of <paramref name="jobIds"/>, a hundred per statement and
    /// by key. A predicate on anything else scans the shared table under update locks on SQL Server, waits behind
    /// rows the specs running beside this one hold, and exhausts the connection pool while it waits. SQL Server is
    /// told to seek: on a database just created it scans for a list of keys too.
    /// </summary>
    public static async Task UpdateAsync(
        IDbSession db,
        IEnumerable<long> jobIds,
        string set,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters
    )
    {
        foreach (var chunk in jobIds.Chunk(100))
        {
            var ids = chunk.Select((id, i) => ($"@p_id{i}", (object?)id)).ToArray();
            var keys = string.Join(", ", ids.Select(p => p.Item1));
            await db.ExecuteRawAsync(
                db.Provider == DbProvider.SqlServer
                    ? $"UPDATE r SET {set} FROM {{schema}}.jobs_state r WITH (FORCESEEK) WHERE r.job_id IN ({keys})"
                    : $"UPDATE {{schema}}.jobs_state SET {set} WHERE job_id IN ({keys})",
                ct,
                [.. parameters, .. ids]
            );
        }
    }
}
