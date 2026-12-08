namespace Acta;

/// <summary>
/// A definition's effective (override-or-default) policy, read straight off the DB-computed
/// <c>*_effective</c> generated columns. The worker overlays this onto its in-memory
/// <see cref="JobDescriptor"/> index so the execution hot path (which reads the descriptor, not the DB)
/// honors operator overrides.
/// </summary>
internal sealed class EffectiveJobPolicy
{
    public readonly JobPriorityCode Priority;
    public readonly int MaxAttempts;
    public readonly int? ConcurrencyLimit;
    public readonly string? RateLimit;
    public readonly string? RateName;
    public readonly string Backoff;
    public readonly int ExecutionTimeoutSeconds;
    public readonly int DeadlineSeconds;
    public readonly DeadlineBehaviorCode DeadlineBehavior;
    public readonly int JobRetentionSeconds;
    public readonly EventRecordingCode EventRecording;
    public readonly AlertProfileCode AlertProfile;
    public readonly FiringFailurePolicyCode FiringFailurePolicy;
    public readonly ScheduledDeliveryCode ScheduledDelivery;
    public readonly string? AlertChannelName;
    public readonly string? RunbookUrl;

    public EffectiveJobPolicy(
        JobPriorityCode Priority,
        int MaxAttempts,
        int? ConcurrencyLimit,
        string? RateLimit,
        string? RateName,
        string Backoff,
        int ExecutionTimeoutSeconds,
        int DeadlineSeconds,
        DeadlineBehaviorCode DeadlineBehavior,
        int JobRetentionSeconds,
        EventRecordingCode EventRecording,
        AlertProfileCode AlertProfile,
        FiringFailurePolicyCode FiringFailurePolicy,
        ScheduledDeliveryCode ScheduledDelivery,
        string? AlertChannelName,
        string? RunbookUrl
    )
    {
        this.Priority = Priority;
        this.MaxAttempts = MaxAttempts;
        this.ConcurrencyLimit = ConcurrencyLimit;
        this.RateLimit = RateLimit;
        this.RateName = RateName;
        this.Backoff = Backoff;
        this.ExecutionTimeoutSeconds = ExecutionTimeoutSeconds;
        this.DeadlineSeconds = DeadlineSeconds;
        this.DeadlineBehavior = DeadlineBehavior;
        this.JobRetentionSeconds = JobRetentionSeconds;
        this.EventRecording = EventRecording;
        this.AlertProfile = AlertProfile;
        this.FiringFailurePolicy = FiringFailurePolicy;
        this.ScheduledDelivery = ScheduledDelivery;
        this.AlertChannelName = AlertChannelName;
        this.RunbookUrl = RunbookUrl;
    }
}
