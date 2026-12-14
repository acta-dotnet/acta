namespace Acta;

/// <summary>
/// One attempt's completion, landing Succeeded or Failed unless a shape field says otherwise, read in this order:
/// <c>WaitSignalName</c> suspends on that signal (Ready when it already arrived), <c>RescheduleEventCode</c> re-arms
/// Ready and names the event a re-arm records at Audit, <c>HandlerStatusCode</c> lands what the handler asked for, and
/// <c>FinalStatus</c> is a recurring fire. <c>EventCode</c> is the attempt's own event, an attempt ending, with <c>Reason</c>
/// its <see cref="EventReason"/>. <c>WaitMs</c> is how long the attempt waited to be claimed, as its claim measured it, which the
/// event stores beside the duration. <c>FailureCount</c> null keeps the row's; <c>RetentionSeconds</c> stamps a terminal landing.
/// </summary>
internal sealed record CompleteExecutionsValues(
    long JobId,
    long ExecutionNumber,
    bool Succeeded,
    byte ResultFormatId,
    ReadOnlyMemory<byte> Result,
    EventCode EventCode,
    string? Reason,
    string? EventMessage,
    int? DurationMs,
    int? WaitMs,
    int? FailureCount,
    int? RetentionSeconds
)
{
    /// <summary>A completion of <paramref name="job"/>'s attempt, carrying the facts its claim read.</summary>
    public CompleteExecutionsValues(
        ClaimedJob job,
        bool Succeeded,
        byte ResultFormatId,
        ReadOnlyMemory<byte> Result,
        EventCode EventCode,
        string? Reason,
        string? EventMessage,
        int? DurationMs,
        int? FailureCount,
        int? RetentionSeconds
    )
        : this(
            job.JobId,
            job.ExecutionNumber,
            Succeeded,
            ResultFormatId,
            Result,
            EventCode,
            Reason,
            EventMessage,
            DurationMs,
            job.WaitMs,
            FailureCount,
            RetentionSeconds
        )
    {
        HasLane = job.LaneId is not null;
        HasParent = job.ParentJobId is not null;
        HasSchedule = job.Kind == JobKindCode.Occurrence;
        DefinitionId = job.DefinitionId;
        TenantId = job.TenantId;
        EventRecording = job.EventRecording;
    }

    /// <summary>JSON members appended after the reason in the event's details, each with its leading comma.</summary>
    public string? ReasonFacts { get; init; }

    public EventCode? RescheduleEventCode { get; init; }

    public int? RescheduleDelaySeconds { get; init; }

    public DateTime? RescheduleResumeAtUtc { get; init; }

    public string? WaitSignalName { get; init; }

    public byte? HandlerStatusCode { get; init; }

    public JobStatusCode? FinalStatus { get; init; }

    public DateTime? JobNextRunAtUtc { get; init; }

    /// <summary>The job is in a lane, as its claim read it; lane_id never changes.</summary>
    public bool HasLane { get; init; }

    /// <summary>The job has a parent, as its claim read it; parent_job_id never changes.</summary>
    public bool HasParent { get; init; }

    /// <summary>The job is a per-occurrence root charged to a schedule, as its claim read it; job_kind_code never changes.</summary>
    public bool HasSchedule { get; init; }

    /// <summary>The job's definition, as its claim read it; definition_id never changes.</summary>
    public int DefinitionId { get; init; }

    /// <summary>The job's tenant, as its claim read it; tenant_id never changes.</summary>
    public int? TenantId { get; init; }

    /// <summary>The job's event recording, as its claim read it (<see cref="ClaimedJob"/>).</summary>
    public EventRecordingCode EventRecording { get; init; }

    /// <summary>
    /// The job's definition raises alerts, as the worker's descriptor reads its effective alert profile: a success past
    /// attempt 1 then writes the event that resolves the alert a failure opened.
    /// </summary>
    public bool AlertsEnabled { get; init; }

    /// <summary>A landing with no shape field, lane, parent, or schedule: the routine writes only its own row, result, and event.</summary>
    public bool IsPlain =>
        RescheduleEventCode is null
        && HandlerStatusCode is null
        && FinalStatus is null
        && WaitSignalName is null
        && !HasLane
        && !HasParent
        && !HasSchedule;
}
