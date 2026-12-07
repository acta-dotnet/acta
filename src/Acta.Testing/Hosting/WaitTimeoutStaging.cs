using System.Globalization;
using System.Text;

namespace Acta.Testing;

/// <summary>
/// The one implementation of "move a bounded group wait past its deadline", shared by
/// <see cref="IActaTestHost.ForceGroupWaitTimeoutDueAsync"/> and by the conformance specs that drive a
/// WorkerRuntime directly instead of a test host. Two copies of it could disagree about which rows a
/// staged expiry moves, and the failure mode is a test that reads as passing.
/// </summary>
internal static class WaitTimeoutStaging
{
    /// <summary>
    /// Rewrites every stored group deadline on <paramref name="jobId"/> to <paramref name="dueAtUtc"/>
    /// and moves every armed child latch to the same instant, which is what real elapsed time would do
    /// to both. Rewinding the latches alone would leave the deadline ahead of the clock and let a member
    /// armed after it start a fresh countdown. Returns how many group deadlines were moved, so the
    /// caller can decide whether finding none is an error. <paramref name="deadlineName"/> narrows the
    /// write to one group on a job holding several, which the public helper deliberately does not
    /// expose: an author has no way to know a deadline's derived name.
    /// </summary>
    public static async Task<int> ForceGroupWaitDueAsync(
        IDbSession db,
        long jobId,
        DateTime dueAtUtc,
        CancellationToken ct,
        string? deadlineName = null
    )
    {
        var deadlines = await FindGroupDeadlinesAsync(db, jobId, deadlineName, ct);
        if (deadlines.Count == 0)
        {
            return 0;
        }

        // The bytes are written directly rather than through the payload serializer registry, because
        // this helper holds a db session and nothing else, and JSON for a long is its invariant decimal
        // digits either way. What the shortcut cannot see is a change of payload format on the sink, so
        // the format id is checked rather than assumed: a mismatch means the sink moved and this write
        // would quietly store bytes the runtime cannot read back.
        var value = Encoding.UTF8.GetBytes(dueAtUtc.Ticks.ToString(CultureInfo.InvariantCulture));
        foreach (var name in deadlines)
        {
            await db.From<CheckpointEntity>()
                .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Variable && c.CheckpointName == name)
                .UpdateOnlyAsync(() => new CheckpointEntity { Value = value, ModifiedAtUtc = DbFn.UtcNow }, ct);
        }

        await db.From<CheckpointEntity>()
            .Where(c =>
                c.JobId == jobId && c.Kind == CheckpointKindCode.Child && c.Status == CheckpointStatusCode.Pending && c.DueAtUtc != null
            )
            .UpdateOnlyAsync(() => new CheckpointEntity { DueAtUtc = dueAtUtc, ModifiedAtUtc = DbFn.UtcNow }, ct);

        return deadlines.Count;
    }

    /// <summary>
    /// Filtered in memory rather than in the query: the deadline's name is a prefix match on a framework-owned
    /// key, and a job carries a handful of variables at most.
    /// </summary>
    private static async Task<IReadOnlyList<string>> FindGroupDeadlinesAsync(
        IDbSession db,
        long jobId,
        string? deadlineName,
        CancellationToken ct
    )
    {
        var variables = await db.From<CheckpointEntity>()
            .Where(c => c.JobId == jobId && c.Kind == CheckpointKindCode.Variable)
            .ToListAsync(ct);
        var deadlines = variables
            .Where(c => c.CheckpointName.StartsWith(JobContext.GroupDeadlinePrefix, StringComparison.Ordinal))
            .Where(c => deadlineName is null || c.CheckpointName == deadlineName)
            .ToList();

        foreach (var deadline in deadlines)
        {
            if (deadline.ValueFormatId != JobPayloadFormat.Json.Id)
            {
                throw new InvalidOperationException(
                    $"Group deadline '{deadline.CheckpointName}' on job {jobId} carries payload format {deadline.ValueFormatId}, not JSON. "
                        + "The staging helper writes the deadline as JSON ticks and has to move with the sink that stores it."
                );
            }
        }

        return [.. deadlines.Select(c => c.CheckpointName)];
    }
}
