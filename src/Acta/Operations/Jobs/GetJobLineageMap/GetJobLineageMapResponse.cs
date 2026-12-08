namespace Acta;

/// <summary>
/// A map around one job: its nearest ancestors, the job itself with its newest steps and the wait it is suspended on, and its direct
/// children. Each list that was cut says so in its hasMore member.
/// </summary>
public sealed class GetJobLineageMapResponse
{
    /// <summary>The job's nearest ancestors, at most 50, the farthest first and its parent last.</summary>
    public IReadOnlyList<GetJobLineageMapNode> Ancestors { get; init; }

    /// <summary>Whether the lineage has more ancestors than the ones listed.</summary>
    public bool AncestorsHasMore { get; init; }

    /// <summary>The focused job.</summary>
    public GetJobLineageMapNode Job { get; init; }

    /// <summary>The focused job's newest steps, at most 50, oldest first; stepsHasMore says when older ones were left out.</summary>
    public IReadOnlyList<GetJobLineageMapStep> Steps { get; init; }

    /// <summary>Whether the job has older steps than the ones listed.</summary>
    public bool StepsHasMore { get; init; }

    /// <summary>The wait the job is suspended on; null when it is not waiting.</summary>
    public GetJobLineageMapWait? ActiveWait { get; init; }

    /// <summary>The job's direct children, at most the limit asked for, which is 100 on the job detail read.</summary>
    public IReadOnlyList<GetJobLineageMapChild> Children { get; init; }

    /// <summary>Whether the job has more children than the ones listed.</summary>
    public bool ChildrenHasMore { get; init; }

    public GetJobLineageMapResponse(
        IReadOnlyList<GetJobLineageMapNode> Ancestors,
        bool AncestorsHasMore,
        GetJobLineageMapNode Job,
        IReadOnlyList<GetJobLineageMapStep> Steps,
        bool StepsHasMore,
        GetJobLineageMapWait? ActiveWait,
        IReadOnlyList<GetJobLineageMapChild> Children,
        bool ChildrenHasMore
    )
    {
        this.Ancestors = Ancestors;
        this.AncestorsHasMore = AncestorsHasMore;
        this.Job = Job;
        this.Steps = Steps;
        this.StepsHasMore = StepsHasMore;
        this.ActiveWait = ActiveWait;
        this.Children = Children;
        this.ChildrenHasMore = ChildrenHasMore;
    }
}
