using System.Data.Common;

namespace Acta;

/// <summary>
/// <see cref="IJobs.GetLineageMapAsync"/>: resolves the lookup, reads the focus, ancestors, steps, checkpoints,
/// and children in one round trip, and maps them.
/// </summary>
internal sealed class GetJobLineageMapHandler(GetJobIdHandler getJobId, IDbSession session)
{
    /// <summary>The nearest ancestors a map carries.</summary>
    internal const int AncestorLimit = 50;

    /// <summary>The newest steps a map carries.</summary>
    internal const int StepLimit = 50;

    /// <summary>The most direct children a map carries, whatever the options ask.</summary>
    internal const int MaxChildLimit = 1000;

    public async Task<GetJobLineageMapResponse?> HandleAsync(GetJobLineageMapQuery query, CancellationToken ct)
    {
        if (await getJobId.HandleAsync(new GetJobIdQuery(query.Job), ct) is not { JobId: var jobId })
        {
            return null;
        }

        // Clamp the child limit and fetch one extra so the map can flag a truncated set from the tail.
        var childLimit = Math.Clamp(query.Options?.ChildLimit ?? 100, 1, MaxChildLimit);
        var data = await ReadAsync(jobId, childLimit + 1, ct);
        return data is null ? null : Map(data, childLimit);
    }

    /// <summary>The lineage sets by job id with at most <paramref name="childFetchLimit"/> children, or null when no row matches.</summary>
    internal async ValueTask<GetJobLineageMapRows?> ReadAsync(long jobId, int childFetchLimit, CancellationToken ct) =>
        await session.QueryAsync<GetJobLineageMapRows?>(
            "GetJobLineageMap",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Job.JobId, jobId);
                cmd.Add(session.Dialect, ActaSchema.Sql.ChildFetchLimit, childFetchLimit);
                cmd.Add(session.Dialect, ActaSchema.Sql.StepFetchLimit, StepLimit + 1);
                cmd.Add(session.Dialect, ActaSchema.Sql.AncestorFetchLimit, AncestorLimit + 1);
            },
            async (reader, token) =>
            {
                var readJob = DbProjectionResolver.Resolve<GetJobLineageMapNode>(session.LedgerName);
                var readStep = DbProjectionResolver.Resolve<GetJobLineageMapStepRow>();
                var readCheckpoint = DbProjectionResolver.Resolve<GetJobLineageMapCheckpointRow>(session.LedgerName);
                var readChild = DbProjectionResolver.Resolve<GetJobLineageMapChild>(session.LedgerName);

                GetJobLineageMapNode? focus = null;
                while (await reader.ReadAsync(token))
                {
                    focus = readJob(reader);
                }

                var ancestors = await ReadNextAsync(readJob);
                var steps = await ReadNextAsync(readStep);
                var checkpoints = await ReadNextAsync(readCheckpoint);
                var children = await ReadNextAsync(readChild);
                return focus is null ? null : new GetJobLineageMapRows(focus, ancestors, steps, checkpoints, children);

                async Task<List<T>> ReadNextAsync<T>(Func<DbDataReader, T> read)
                {
                    var rows = new List<T>();
                    if (await reader.NextResultAsync(token))
                    {
                        while (await reader.ReadAsync(token))
                        {
                            rows.Add(read(reader));
                        }
                    }

                    return rows;
                }
            },
            ct
        );

    /// <summary>
    /// Maps the rows to a <see cref="GetJobLineageMapResponse"/>: the focus job, its ancestor context, its steps, the durable wait
    /// it is blocked on, and its direct children. A pure function over the rows plus the child limit; the read fetches
    /// one row past each limit so the tail row here sets each set's <c>HasMore</c> without a second query.
    /// </summary>
    internal static GetJobLineageMapResponse Map(GetJobLineageMapRows data, int childLimit)
    {
        var hasMore = data.Children.Count > childLimit;
        IReadOnlyList<GetJobLineageMapChild> children = hasMore ? [.. data.Children.Take(childLimit)] : data.Children;

        // Steps arrive newest first, ancestors farthest first; each set keeps its limit nearest the focus, in reading order.
        var stepsHasMore = data.Steps.Count > StepLimit;
        var steps = data
            .Steps.Take(StepLimit)
            .Reverse()
            .Select(static s => new GetJobLineageMapStep(s.StepName, s.Status, s.Status.Description))
            .ToList();
        var ancestorsHasMore = data.Ancestors.Count > AncestorLimit;
        IReadOnlyList<GetJobLineageMapNode> ancestors = ancestorsHasMore
            ? [.. data.Ancestors.Skip(data.Ancestors.Count - AncestorLimit)]
            : data.Ancestors;

        return new GetJobLineageMapResponse(
            ancestors,
            ancestorsHasMore,
            data.Focus,
            steps,
            stepsHasMore,
            FindWait(data.Checkpoints),
            children,
            hasMore
        );
    }

    /// <summary>
    /// The focused job is blocked on a pending signal, child latch, or timer checkpoint; the
    /// precedence is the explanation's (a job awaits one primitive at a time, and a signal is the
    /// operator-actionable one). Each carries its due, so a map shows a bounded wait's deadline and
    /// leaves an unbounded wait's null; a parent parked on a child is the case a lineage map exists
    /// to show.
    /// </summary>
    private static GetJobLineageMapWait? FindWait(IReadOnlyList<GetJobLineageMapCheckpointRow> checkpoints)
    {
        foreach (var c in checkpoints)
        {
            if (c.Kind == CheckpointKindCode.Signal && c.Status == CheckpointStatusCode.Pending)
            {
                return new GetJobLineageMapWait(CheckpointKindCode.Signal, c.CheckpointName, c.DueAtUtc);
            }
        }
        foreach (var c in checkpoints)
        {
            if (c.Kind == CheckpointKindCode.Child && c.Status == CheckpointStatusCode.Pending)
            {
                return new GetJobLineageMapWait(
                    CheckpointKindCode.Child,
                    c.ChildName ?? c.CheckpointName,
                    c.DueAtUtc,
                    c.ChildJobRef,
                    c.ChildName
                );
            }
        }
        foreach (var c in checkpoints)
        {
            if (c.Kind == CheckpointKindCode.Timer && c.Status == CheckpointStatusCode.Pending)
            {
                return new GetJobLineageMapWait(CheckpointKindCode.Timer, c.CheckpointName, c.DueAtUtc);
            }
        }
        return null;
    }
}

/// <summary>The five result sets the lineage read returns for one focused Job; the job nodes bind the public models.</summary>
internal sealed class GetJobLineageMapRows
{
    public readonly GetJobLineageMapNode Focus;
    public readonly IReadOnlyList<GetJobLineageMapNode> Ancestors;
    public readonly IReadOnlyList<GetJobLineageMapStepRow> Steps;
    public readonly IReadOnlyList<GetJobLineageMapCheckpointRow> Checkpoints;
    public readonly IReadOnlyList<GetJobLineageMapChild> Children;

    public GetJobLineageMapRows(
        GetJobLineageMapNode Focus,
        IReadOnlyList<GetJobLineageMapNode> Ancestors,
        IReadOnlyList<GetJobLineageMapStepRow> Steps,
        IReadOnlyList<GetJobLineageMapCheckpointRow> Checkpoints,
        IReadOnlyList<GetJobLineageMapChild> Children
    )
    {
        this.Focus = Focus;
        this.Ancestors = Ancestors;
        this.Steps = Steps;
        this.Checkpoints = Checkpoints;
        this.Children = Children;
    }
}

/// <summary>One <c>steps</c> row of the focused Job for the lineage read, in SELECT order.</summary>
[DbProjection]
internal sealed class GetJobLineageMapStepRow
{
    public readonly string StepName;
    public readonly StepStatusCode Status;

    public GetJobLineageMapStepRow(string StepName, StepStatusCode Status)
    {
        this.StepName = StepName;
        this.Status = Status;
    }
}

/// <summary>One <c>checkpoints</c> row of the focused Job for the lineage read, in SELECT order; a child latch carries its child's ref and name.</summary>
[DbProjection]
internal sealed class GetJobLineageMapCheckpointRow
{
    public readonly CheckpointKindCode Kind;
    public readonly string CheckpointName;
    public readonly CheckpointStatusCode? Status;
    public readonly DateTime? DueAtUtc;
    public readonly JobRef? ChildJobRef;
    public readonly string? ChildName;

    public GetJobLineageMapCheckpointRow(
        CheckpointKindCode Kind,
        string CheckpointName,
        CheckpointStatusCode? Status,
        DateTime? DueAtUtc,
        JobRef? ChildJobRef = null,
        string? ChildName = null
    )
    {
        this.Kind = Kind;
        this.CheckpointName = CheckpointName;
        this.Status = Status;
        this.DueAtUtc = DueAtUtc;
        this.ChildJobRef = ChildJobRef;
        this.ChildName = ChildName;
    }
}
