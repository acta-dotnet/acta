namespace Acta;

/// <summary>
/// One claimed row: what dispatch needs, the <c>concurrency_key</c> lock slot included, without re-reading <c>jobs</c>;
/// tags and schedules load on demand, never in the hot claim. A completion matches on worker and
/// <c>ExecutionNumber</c>, which only a claim moves, and trusts as the claim read them <c>Kind</c>,
/// <c>ParentJobId</c>, and <c>LaneId</c>, which never change after insert, and <c>EventRecording</c>, which only a
/// recurring slot changes, and a slot never lands plain. <c>FailureCount</c> feeds the failure budget computed at
/// completion; <c>WaitMs</c> is how long the job sat due before this claim, at <c>ClaimedAtUtc</c> on the database's clock.
/// </summary>
internal sealed record ClaimedJob(
    long JobId,
    JobRef JobRef,
    JobKind Kind,
    int DefinitionId,
    long? ParentJobId,
    int? TenantId,
    string? CorrelationKey,
    string? ConcurrencyKey,
    byte InputFormatId,
    ReadOnlyMemory<byte> Input,
    EventRecording EventRecording,
    long? LaneId,
    JobPriority Priority,
    DateTime? NextRunAtUtc,
    long ExecutionNumber,
    int FailureCount,
    DateTime CreatedAtUtc,
    int? WaitMs,
    DateTime? ClaimedAtUtc
)
{
    /// <summary>Reads a job row of either claim routine; the horizon sentinel row is the claim scan's own.</summary>
    public static ClaimedJob From(IClaimColumns row) =>
        new(
            JobId: row.JobId!.Value,
            JobRef: Required(row.JobRef, "job_ref"),
            Kind: Required(row.JobKindCode, "job_kind_code"),
            DefinitionId: Required(row.DefinitionId, "definition_id"),
            ParentJobId: row.ParentJobId,
            TenantId: row.TenantId,
            CorrelationKey: row.CorrelationKey,
            ConcurrencyKey: row.ConcurrencyKey,
            InputFormatId: Required(row.InputFormatId, "input_format_id"),
            Input: row.Input ?? ReadOnlyMemory<byte>.Empty,
            EventRecording: Required(row.EventRecordingCode, "event_recording_code"),
            LaneId: row.LaneId,
            Priority: Required(row.JobPriorityCode, "job_priority_code"),
            NextRunAtUtc: row.NextRunAtUtc,
            ExecutionNumber: Required(row.ExecutionNumber, "execution_number"),
            FailureCount: Required(row.FailureCount, "failure_count"),
            CreatedAtUtc: Required(row.CreatedAtUtc, "created_at_utc"),
            WaitMs: row.NextRunAtUtc is { } dueAtUtc && row.DbNowUtc is { } claimedAtUtc ? WaitMsBetween(dueAtUtc, claimedAtUtc) : null,
            ClaimedAtUtc: row.DbNowUtc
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
