namespace Acta;

/// <summary>
/// One claimed row: the full job row needed to dispatch, and for the runner to take the <c>concurrency_key</c> lock slot
/// before the handler, without re-reading <c>jobs</c>; tags and schedules load separately on demand, never joined into
/// the hot claim. <c>FailureCount</c> feeds the failure-budget decision computed in C# at completion; a completion
/// matches on worker and <c>ExecutionNumber</c>, which only a claim moves. <c>LaneId</c>, <c>ParentJobId</c>, and
/// <c>ScheduleId</c> (the schedule that admitted a per-occurrence root) never change after insert, so the completion
/// trusts them as the claim read them. <c>WaitMs</c> is how long the job sat due before this claim, which its completion records.
/// </summary>
internal sealed record ClaimedJob(
    long JobId,
    JobRef JobRef,
    int DefinitionId,
    int? TenantId,
    long ExecutionNumber,
    string? CorrelationKey,
    string? ConcurrencyKey,
    byte InputFormatId,
    ReadOnlyMemory<byte> Input,
    DateTime? NextRunAtUtc,
    DateTime CreatedAtUtc,
    int FailureCount,
    long? LaneId = null,
    long? ParentJobId = null,
    JobKindCode Kind = JobKindCode.Ordinary,
    int? ScheduleId = null,
    int? WaitMs = null
)
{
    /// <summary>Reads a job row of either claim routine; the horizon sentinel row is the claim scan's own.</summary>
    public static ClaimedJob From(IClaimColumns row) =>
        new(
            JobId: row.JobId!.Value,
            JobRef: Required(row.JobRef, "job_ref"),
            DefinitionId: Required(row.DefinitionId, "definition_id"),
            TenantId: row.TenantId,
            ExecutionNumber: Required(row.ExecutionNumber, "execution_number"),
            CorrelationKey: row.CorrelationKey,
            ConcurrencyKey: row.ConcurrencyKey,
            InputFormatId: Required(row.InputFormatId, "input_format_id"),
            Input: row.Input ?? ReadOnlyMemory<byte>.Empty,
            NextRunAtUtc: row.NextRunAtUtc,
            CreatedAtUtc: Required(row.CreatedAtUtc, "created_at_utc"),
            FailureCount: Required(row.FailureCount, "failure_count"),
            LaneId: row.LaneId,
            ParentJobId: row.ParentJobId,
            Kind: Required(row.JobKindCode, "job_kind_code"),
            ScheduleId: row.ScheduleId,
            WaitMs: row.NextRunAtUtc is { } dueAtUtc && row.DbNowUtc is { } claimedAtUtc ? WaitMsBetween(dueAtUtc, claimedAtUtc) : null
        );

    /// <summary>
    /// The whole milliseconds from the due instant to the claim: 0 when clock rounding puts the claim first, and
    /// <see cref="int.MaxValue"/> past the range of the int column that stores it.
    /// </summary>
    internal static int WaitMsBetween(DateTime dueAtUtc, DateTime claimedAtUtc)
    {
        var waited = (claimedAtUtc - dueAtUtc).TotalMilliseconds;
        return waited <= 0 ? 0
            : waited >= int.MaxValue ? int.MaxValue
            : (int)waited;
    }

    private static T Required<T>(T? value, string column)
        where T : struct => value ?? throw new InvalidOperationException($"claim returned a job row with NULL {column}.");
}
