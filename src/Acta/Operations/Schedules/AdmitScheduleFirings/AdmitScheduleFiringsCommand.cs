namespace Acta;

/// <summary>
/// One admission pass's plan for one namespace: a group per slot or per per-occurrence schedule (admit a firing, or
/// only move cursors) and a row per schedule the group read, linked to it by ordinal. Each carries the versions it was
/// planned against; a group applies whole or not at all. Decision event details are built here, so the SQL stores them
/// without formatting an instant.
/// </summary>
internal sealed class AdmitScheduleFiringsCommand
{
    public readonly int NamespaceId;
    public readonly IReadOnlyList<AdmitScheduleFiringsGroup> Groups;
    public readonly IReadOnlyList<AdmitScheduleFiringsValues> Rows;

    public AdmitScheduleFiringsCommand(
        int NamespaceId,
        IReadOnlyList<AdmitScheduleFiringsGroup> Groups,
        IReadOnlyList<AdmitScheduleFiringsValues> Rows
    )
    {
        this.NamespaceId = NamespaceId;
        this.Groups = Groups;
        this.Rows = Rows;
    }
}

/// <summary>
/// One group of a plan. A slot group names the slot and the version it read. A per-occurrence group names its schedule
/// and the state version its capacity was read under, and when it admits, the root the firing becomes: a ref minted
/// here, the key no occurrence is admitted under twice, and for a manual firing the operator's note, name, and key.
/// </summary>
internal sealed class AdmitScheduleFiringsGroup
{
    public readonly int Ordinal;
    public readonly long? JobId;
    public readonly long? ExpectedJobVersion;
    public readonly int? ScheduleId;
    public readonly long? ExpectedStateVersion;
    public readonly bool Admit;
    public readonly string? Envelope;
    public readonly Guid? JobRef;
    public readonly string? IdempotencyKey;
    public readonly string? TriggerMessage;
    public readonly string? TriggerActor;
    public readonly string? TriggerDetails;

    public AdmitScheduleFiringsGroup(
        int Ordinal,
        long? JobId,
        long? ExpectedJobVersion,
        int? ScheduleId,
        long? ExpectedStateVersion,
        bool Admit,
        string? Envelope,
        Guid? JobRef = null,
        string? IdempotencyKey = null,
        string? TriggerMessage = null,
        string? TriggerActor = null,
        string? TriggerDetails = null
    )
    {
        this.Ordinal = Ordinal;
        this.JobId = JobId;
        this.ExpectedJobVersion = ExpectedJobVersion;
        this.ScheduleId = ScheduleId;
        this.ExpectedStateVersion = ExpectedStateVersion;
        this.Admit = Admit;
        this.Envelope = Envelope;
        this.JobRef = JobRef;
        this.IdempotencyKey = IdempotencyKey;
        this.TriggerMessage = TriggerMessage;
        this.TriggerActor = TriggerActor;
        this.TriggerDetails = TriggerDetails;
    }
}

/// <summary>
/// One schedule a group read, at its state version and the declaration version its capacity and policies came from: its
/// new cursor fields, the audit each decision leaves, the error of an evaluation that has just started failing, and
/// whether an expired occurrence pauses it for an operator. A check-only row writes nothing; it fails its group when
/// either version moved.
/// </summary>
internal sealed class AdmitScheduleFiringsValues
{
    public readonly int GroupOrdinal;
    public readonly int ScheduleId;
    public readonly string ScheduleName;
    public readonly long ExpectedVersion;
    public readonly long ExpectedScheduleVersion;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly DateTime? NextEvaluationAtUtc;
    public readonly ScheduleEvaluationStatusCode EvaluationStatus;
    public readonly bool PauseEnded;
    public readonly string? AdmittedDetails;
    public readonly string? SkippedDetails;
    public readonly string? ExpiredDetails;
    public readonly string? EvaluationError;
    public readonly bool ExpirePaused;
    public readonly bool CheckOnly;

    public AdmitScheduleFiringsValues(
        int GroupOrdinal,
        int ScheduleId,
        string ScheduleName,
        long ExpectedVersion,
        long ExpectedScheduleVersion,
        DateTime? NextOccurrenceAtUtc,
        DateTime? NextEvaluationAtUtc,
        ScheduleEvaluationStatusCode EvaluationStatus,
        bool PauseEnded,
        string? AdmittedDetails,
        string? SkippedDetails,
        string? ExpiredDetails,
        string? EvaluationError,
        bool ExpirePaused,
        bool CheckOnly = false
    )
    {
        this.GroupOrdinal = GroupOrdinal;
        this.ScheduleId = ScheduleId;
        this.ScheduleName = ScheduleName;
        this.ExpectedVersion = ExpectedVersion;
        this.ExpectedScheduleVersion = ExpectedScheduleVersion;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.NextEvaluationAtUtc = NextEvaluationAtUtc;
        this.EvaluationStatus = EvaluationStatus;
        this.PauseEnded = PauseEnded;
        this.AdmittedDetails = AdmittedDetails;
        this.SkippedDetails = SkippedDetails;
        this.ExpiredDetails = ExpiredDetails;
        this.EvaluationError = EvaluationError;
        this.ExpirePaused = ExpirePaused;
        this.CheckOnly = CheckOnly;
    }

    /// <summary>A schedule the group read and leaves as it is, so the group still applies only at what it read.</summary>
    public static AdmitScheduleFiringsValues Check(
        int groupOrdinal,
        int scheduleId,
        string scheduleName,
        long stateVersion,
        long scheduleVersion
    ) =>
        new(
            groupOrdinal,
            scheduleId,
            scheduleName,
            stateVersion,
            scheduleVersion,
            null,
            null,
            default,
            false,
            null,
            null,
            null,
            null,
            false,
            true
        );
}
