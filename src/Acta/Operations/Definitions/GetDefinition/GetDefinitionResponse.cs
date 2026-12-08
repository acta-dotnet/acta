using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// One definition: its identity and status, the types and formats of its input and result, each policy as the value the code
/// declares and the value in force, and the operator's overrides of them. A definition is addressed by its namespace and name.
/// </summary>
public sealed class GetDefinitionResponse
{
    /// <summary>The definition's internal id; the JSON omits it.</summary>
    [JsonIgnore]
    public int DefinitionId { get; init; }

    /// <summary>The definition's namespace.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The definition's name within its namespace.</summary>
    public string JobName { get; init; }

    /// <summary>The definition's status.</summary>
    public DefinitionStatusCode Status { get; init; }

    /// <summary>A hash of everything the code declares for the definition; operator overrides are not part of it.</summary>
    public string DefinitionHash { get; init; }

    /// <summary>The app version whose deploy introduced the definition; no other deploy changes it.</summary>
    public string CreatedDeploymentVersion { get; init; }

    /// <summary>The full name of the type the handler takes as input, as its code spells it.</summary>
    public string InputTypeName { get; init; }

    /// <summary>The id of the payload format the input is stored in.</summary>
    public byte InputFormatId { get; init; }

    /// <summary>The name of the payload format the input is stored in.</summary>
    public string InputFormatName { get; init; }

    /// <summary>The full name of the type the handler returns, as its code spells it; null when it returns nothing.</summary>
    public string? ResultTypeName { get; init; }

    /// <summary>The id of the payload format the result is stored in.</summary>
    public byte ResultFormatId { get; init; }

    /// <summary>The name of the payload format the result is stored in.</summary>
    public string ResultFormatName { get; init; }

    /// <summary>The priority the code declares for the definition's jobs.</summary>
    public JobPriorityCode Priority { get; init; }

    /// <summary>The priority in force: the override when there is one, else the declared one.</summary>
    public JobPriorityCode PriorityEffective { get; init; }

    /// <summary>The declared retry budget: how many attempts in a row may fail before a job ends failed.</summary>
    public int MaxAttempts { get; init; }

    /// <summary>The retry budget in force: the override when there is one, else the declared one.</summary>
    public int MaxAttemptsEffective { get; init; }

    /// <summary>The declared concurrency limit: how many attempts of the definition may run at once, 1 to 1024; null declares none.</summary>
    public int? ConcurrencyLimit { get; init; }

    /// <summary>The concurrency limit in force: the override when there is one, else the declared one; null when neither sets one.</summary>
    public int? ConcurrencyLimitEffective { get; init; }

    /// <summary>The declared rate limit, written N/s, N/m, or N/h: it paces how often attempts are admitted, not when they start, and is no hard cap on a burst, since a turn admitted late can land beside an on-time one. Null declares none.</summary>
    public string? RateLimit { get; init; }

    /// <summary>The rate limit in force: the override when there is one, else the declared one; null when neither sets one.</summary>
    public string? RateLimitEffective { get; init; }

    /// <summary>The meter the rate limit spends from, shared by every definition that names it; null means the definition's own name.</summary>
    public string? RateName { get; init; }

    /// <summary>The lane the definition's jobs run in, when the code declares one.</summary>
    public string? Lane { get; init; }

    /// <summary>The declared retry backoff, as an expression such as 1m..8h x2 ~10%: the first retry waits 1m, each next one twice as long up to 8h, and each delay moves at random by up to 10% either way.</summary>
    public string Backoff { get; init; }

    /// <summary>The backoff in force: the override when there is one, else the declared one.</summary>
    public string BackoffEffective { get; init; }

    /// <summary>The declared limit on one attempt's run time, in seconds; past it the handler's cancellation token fires.</summary>
    public int ExecutionTimeoutSeconds { get; init; }

    /// <summary>The execution timeout in force: the override when there is one, else the declared one.</summary>
    public int ExecutionTimeoutSecondsEffective { get; init; }

    /// <summary>The declared deadline for a whole job, in seconds from its creation; 0 declares none.</summary>
    public int DeadlineSeconds { get; init; }

    /// <summary>The deadline in force: the override when there is one, else the declared one.</summary>
    public int DeadlineSecondsEffective { get; init; }

    /// <summary>What the code declares happens to a job past its deadline.</summary>
    public DeadlineBehaviorCode DeadlineBehavior { get; init; }

    /// <summary>The deadline behavior in force: the override when there is one, else the declared one.</summary>
    public DeadlineBehaviorCode DeadlineBehaviorEffective { get; init; }

    /// <summary>The declared time a finished job is kept before retention deletes it, in seconds.</summary>
    public int JobRetentionSeconds { get; init; }

    /// <summary>The retention time in force: the override when there is one, else the declared one.</summary>
    public int JobRetentionSecondsEffective { get; init; }

    /// <summary>How much of a job's history the code declares is recorded as events.</summary>
    public EventRecordingCode EventRecording { get; init; }

    /// <summary>The event recording in force: the override when there is one, else the declared one.</summary>
    public EventRecordingCode EventRecordingEffective { get; init; }

    /// <summary>When, as the code declares it, the engine raises alerts for the definition's jobs on its own.</summary>
    public AlertProfileCode AlertProfile { get; init; }

    /// <summary>The alert profile in force: the override when there is one, else the declared one.</summary>
    public AlertProfileCode AlertProfileEffective { get; init; }

    /// <summary>What a firing that fails for good does to the definition's schedules: they continue, or scheduling pauses.</summary>
    public FiringFailurePolicyCode FiringFailurePolicy { get; init; }

    /// <summary>How schedules deliver the definition's work: by firing its one permanent job again and again, or by enqueueing a new job for each occurrence.</summary>
    public ScheduledDeliveryCode ScheduledDelivery { get; init; }

    /// <summary>The alert channel the code declares for the definition's automatic alerts.</summary>
    public string? AlertChannelName { get; init; }

    /// <summary>The alert channel in force: the override when there is one, else the declared one.</summary>
    public string? AlertChannelNameEffective { get; init; }

    /// <summary>The runbook link the code declares, shown on the definition's alerts and in the dashboard.</summary>
    public string? RunbookUrl { get; init; }

    /// <summary>The runbook link in force: the override when there is one, else the declared one.</summary>
    public string? RunbookUrlEffective { get; init; }

    /// <summary>The display name the code declares for the definition.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The display name in force: the override when there is one, else the declared one.</summary>
    public string? DisplayNameEffective { get; init; }

    /// <summary>The description the code declares for the definition.</summary>
    public string? Description { get; init; }

    /// <summary>The description in force: the override when there is one, else the declared one.</summary>
    public string? DescriptionEffective { get; init; }

    /// <summary>The operator's overrides, in the shape the overrides update takes: change members of it and send it back whole.</summary>
    public DefinitionPolicyOverrides Overrides { get; init; }

    /// <summary>When the row was created, in UTC.</summary>
    public DateTime CreatedAtUtc { get; init; }

    /// <summary>When the row last changed, in UTC.</summary>
    public DateTime ModifiedAtUtc { get; init; }

    /// <summary>The definition's version, which every change to it increments; the overrides update and the retire take it as expectedVersion.</summary>
    public long Version { get; init; }

    public GetDefinitionResponse(
        int DefinitionId,
        string JobNamespace,
        string JobName,
        DefinitionStatusCode Status,
        string DefinitionHash,
        string CreatedDeploymentVersion,
        string InputTypeName,
        byte InputFormatId,
        string InputFormatName,
        string? ResultTypeName,
        byte ResultFormatId,
        string ResultFormatName,
        JobPriorityCode Priority,
        JobPriorityCode PriorityEffective,
        int MaxAttempts,
        int MaxAttemptsEffective,
        int? ConcurrencyLimit,
        int? ConcurrencyLimitEffective,
        string? RateLimit,
        string? RateLimitEffective,
        string? RateName,
        string? Lane,
        string Backoff,
        string BackoffEffective,
        int ExecutionTimeoutSeconds,
        int ExecutionTimeoutSecondsEffective,
        int DeadlineSeconds,
        int DeadlineSecondsEffective,
        DeadlineBehaviorCode DeadlineBehavior,
        DeadlineBehaviorCode DeadlineBehaviorEffective,
        int JobRetentionSeconds,
        int JobRetentionSecondsEffective,
        EventRecordingCode EventRecording,
        EventRecordingCode EventRecordingEffective,
        AlertProfileCode AlertProfile,
        AlertProfileCode AlertProfileEffective,
        FiringFailurePolicyCode FiringFailurePolicy,
        ScheduledDeliveryCode ScheduledDelivery,
        string? AlertChannelName,
        string? AlertChannelNameEffective,
        string? RunbookUrl,
        string? RunbookUrlEffective,
        string? DisplayName,
        string? DisplayNameEffective,
        string? Description,
        string? DescriptionEffective,
        DefinitionPolicyOverrides Overrides,
        DateTime CreatedAtUtc,
        DateTime ModifiedAtUtc,
        long Version
    )
    {
        this.DefinitionId = DefinitionId;
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.Status = Status;
        this.DefinitionHash = DefinitionHash;
        this.CreatedDeploymentVersion = CreatedDeploymentVersion;
        this.InputTypeName = InputTypeName;
        this.InputFormatId = InputFormatId;
        this.InputFormatName = InputFormatName;
        this.ResultTypeName = ResultTypeName;
        this.ResultFormatId = ResultFormatId;
        this.ResultFormatName = ResultFormatName;
        this.Priority = Priority;
        this.PriorityEffective = PriorityEffective;
        this.MaxAttempts = MaxAttempts;
        this.MaxAttemptsEffective = MaxAttemptsEffective;
        this.ConcurrencyLimit = ConcurrencyLimit;
        this.ConcurrencyLimitEffective = ConcurrencyLimitEffective;
        this.RateLimit = RateLimit;
        this.RateLimitEffective = RateLimitEffective;
        this.RateName = RateName;
        this.Lane = Lane;
        this.Backoff = Backoff;
        this.BackoffEffective = BackoffEffective;
        this.ExecutionTimeoutSeconds = ExecutionTimeoutSeconds;
        this.ExecutionTimeoutSecondsEffective = ExecutionTimeoutSecondsEffective;
        this.DeadlineSeconds = DeadlineSeconds;
        this.DeadlineSecondsEffective = DeadlineSecondsEffective;
        this.DeadlineBehavior = DeadlineBehavior;
        this.DeadlineBehaviorEffective = DeadlineBehaviorEffective;
        this.JobRetentionSeconds = JobRetentionSeconds;
        this.JobRetentionSecondsEffective = JobRetentionSecondsEffective;
        this.EventRecording = EventRecording;
        this.EventRecordingEffective = EventRecordingEffective;
        this.AlertProfile = AlertProfile;
        this.AlertProfileEffective = AlertProfileEffective;
        this.FiringFailurePolicy = FiringFailurePolicy;
        this.ScheduledDelivery = ScheduledDelivery;
        this.AlertChannelName = AlertChannelName;
        this.AlertChannelNameEffective = AlertChannelNameEffective;
        this.RunbookUrl = RunbookUrl;
        this.RunbookUrlEffective = RunbookUrlEffective;
        this.DisplayName = DisplayName;
        this.DisplayNameEffective = DisplayNameEffective;
        this.Description = Description;
        this.DescriptionEffective = DescriptionEffective;
        this.Overrides = Overrides;
        this.CreatedAtUtc = CreatedAtUtc;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.Version = Version;
    }
}
