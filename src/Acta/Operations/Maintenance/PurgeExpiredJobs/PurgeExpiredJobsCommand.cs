namespace Acta;

/// <summary>
/// One batch of the jobs walk of one namespace: it reads the jobs whose retention ran out before <see cref="CutoffUtc"/>,
/// in order of that date after <see cref="After"/>, and deletes the ones its guards let go; null starts at the oldest.
/// </summary>
internal sealed class PurgeExpiredJobsCommand
{
    public readonly int NamespaceId;
    public readonly DateTime CutoffUtc;
    public readonly int BatchSize;
    public readonly RetentionCursor? After;
    public readonly string? ProtectedJobIdsJson;

    public PurgeExpiredJobsCommand(
        int NamespaceId,
        DateTime CutoffUtc,
        int BatchSize,
        RetentionCursor? After = null,
        string? ProtectedJobIdsJson = null
    )
    {
        this.NamespaceId = NamespaceId;
        this.CutoffUtc = CutoffUtc;
        this.BatchSize = BatchSize;
        this.After = After;
        this.ProtectedJobIdsJson = ProtectedJobIdsJson;
    }
}
