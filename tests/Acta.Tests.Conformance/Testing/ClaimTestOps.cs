namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// A claim a test builds by hand instead of claiming one: every member is optional, in <see cref="ClaimedJob"/>'s order,
/// so a site names only what it varies.
/// </summary>
internal static class ClaimTestOps
{
    public static ClaimedJob Claimed(
        long jobId = 1,
        JobRef jobRef = default,
        JobKindCode kind = JobKindCode.Ordinary,
        int definitionId = 1,
        long? parentJobId = null,
        int? tenantId = null,
        string? correlationKey = null,
        string? concurrencyKey = null,
        byte inputFormatId = 0,
        ReadOnlyMemory<byte> input = default,
        EventRecordingCode eventRecording = EventRecordingCode.Audit,
        long? laneId = null,
        JobPriorityCode priority = JobPriorityCode.Normal,
        DateTime? nextRunAtUtc = null,
        long executionNumber = 1,
        int failureCount = 0,
        DateTime createdAtUtc = default,
        int? waitMs = null
    ) =>
        new(
            jobId,
            jobRef,
            kind,
            definitionId,
            parentJobId,
            tenantId,
            correlationKey,
            concurrencyKey,
            inputFormatId,
            input,
            eventRecording,
            laneId,
            priority,
            nextRunAtUtc,
            executionNumber,
            failureCount,
            createdAtUtc,
            waitMs
        );
}
