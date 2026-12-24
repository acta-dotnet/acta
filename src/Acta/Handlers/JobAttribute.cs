namespace Acta;

/// <summary>
/// Declares a job definition on a handler method, registering it with the source generator; the
/// operator-facing kebab-case <see cref="Name"/> is the identity copied into SQL, dashboards, and alerts. Two knobs
/// are absent on purpose: no <c>LeaseTtl</c>, since the lease window is one worker-wide value
/// (<c>JobsOptions.Advanced.LeaseTtl</c>) the heartbeat refreshes while a handler runs and a per-definition policy
/// would re-add a JOIN on the hot claim path; and no per-definition <c>ExecutionRetention</c>, since every event row
/// honors the single cluster knob <c>JobsOptions.Retention</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class JobAttribute(string name) : Attribute
{
    /// <summary>
    /// Required kebab-case JobName. Max 128 chars.
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// How many charged failures, a crash included, end the job, or a permanent job's firing: from 1 to 32767, 15 when
    /// unset. The count runs since the job was enqueued, last restarted or, for a permanent job, last fired, and a sleep,
    /// a wait, a reschedule or a completed step between two failures does not set it back. No value is unlimited: a job
    /// that must outlast an outage catches the failure and calls <c>ctx.RescheduleAsync</c>, which charges none.
    /// </summary>
    public int MaxAttempts { get; init; } = 15;

    /// <summary>
    /// How many attempts may execute at once per concurrency key, 1..1024; unset means no limit unless an enqueue
    /// supplied a <c>ConcurrencyKey</c>, which alone means 1. The gate is the key, the enqueue's when there is one
    /// and otherwise the definition name, so two definitions sharing a key share its concurrency slots: capacity is the largest
    /// limit among them, and a smaller-limit definition competes for the first N only, so lowering one never
    /// reduces another's. A changed limit reaches a worker on its next policy reload, so admissions may use the old
    /// limit until every worker has seen it. <see cref="RateLimit"/> is the other gate: how often, not how many.
    /// </summary>
    public int ConcurrencyLimit { get; init; }

    /// <summary>
    /// How often attempts of this definition may start across the namespace's workers: <c>N/s</c>, <c>N/m</c>, or
    /// <c>N/h</c>, N a positive whole number up to 1000 per second, null for no limit. An early job is booked the next
    /// turn, sleeps it out when under a quarter second away, and is otherwise re-armed to it. At a rate of R a second,
    /// any T seconds hold at most R*T+B starts, and at most B start at once, B being one second's worth of the rate and
    /// at least one (<c>600/m</c> bursts ten). Per namespace and <see cref="RateName"/>, independent of
    /// <see cref="ConcurrencyLimit"/>, and operator-overridable.
    /// </summary>
    public string? RateLimit { get; init; }

    /// <summary>
    /// Which meter <see cref="RateLimit"/> spends from, kebab-case; null means the definition name, so a
    /// rate alone throttles just this definition. Definitions sharing a name share one meter and must
    /// declare the same rate, which worker startup enforces. Unlike the rate itself the meter name is code-owned
    /// and has no operator override: moving a definition to another meter changes who it competes with,
    /// which is a contract change, not a dial.
    /// </summary>
    public string? RateName { get; init; }

    /// <summary>
    /// Default lane for this definition's jobs: the jobs of one lane in one namespace run one at a time, in enqueue
    /// order, the equivalent of an SQS FIFO message group. An enqueue's <see cref="JobEnqueueOptions.Lane"/> overrides
    /// it but cannot clear it. Code-owned, with no operator override; a data name, trimmed and lowercased, and checked
    /// at compile time. A laned definition cannot declare a <see cref="ScheduleAttribute"/>.
    /// </summary>
    public string? Lane { get; init; }

    /// <summary>
    /// Strict ordering on claim, with no aging or anti-starvation budget.
    /// </summary>
    public JobPriority Priority { get; init; } = JobPriority.Normal;

    /// <summary>
    /// The delay before a retry: one delay (<c>"30s"</c>), or a curve of first delay, longest delay, factor and jitter
    /// (<c>"1m..8h x2 ~10%"</c>). Jitter is 10% where none is written. Null is the default, <c>"1m..1d x2 ~10%"</c>.
    /// </summary>
    public string? Backoff { get; init; }

    /// <summary>
    /// Per-attempt wall-clock cap, 5 minutes when unset, from one second to 2,147,483 seconds, about 24 days. Cancels the
    /// handler's <c>CancellationToken</c> when exceeded: a handler that stops on it spends an attempt, and one that does
    /// not runs on. Does not span retries. Use Acta duration syntax, e.g. <c>"30s"</c>.
    /// </summary>
    public string? ExecutionTimeout { get; init; }

    /// <summary>
    /// Whole-job wall-clock deadline measured from job creation. Use Acta duration syntax, e.g. <c>"2h"</c>.
    /// Unlike <see cref="ExecutionTimeout"/> it spans retries. Null = no deadline. See
    /// <see cref="DeadlineBehavior"/> for what the engine does when it is exceeded. Cannot be combined
    /// with a permanent job's <c>[Schedule]</c>: that job is created once and lives forever, so the deploy
    /// rejects the pair. A <c>PerOccurrence</c> definition's deadline counts from each root's admission.
    /// </summary>
    public string? Deadline { get; init; }

    /// <summary>
    /// How the engine treats a job past its <see cref="Deadline"/>. Default <c>Strict</c>. Only
    /// meaningful when <see cref="Deadline"/> is set.
    /// </summary>
    public DeadlineBehavior DeadlineBehavior { get; init; } = DeadlineBehavior.Strict;

    /// <summary>
    /// How long a finished job is kept before the retention sweep deletes it, in Acta duration syntax, e.g.
    /// <c>"7d"</c> or <c>"6h"</c>; <c>"0s"</c> deletes it at the next sweep. Acta keeps finished work and its history for
    /// 90 days; change it in one place, and a job that should go sooner or stay longer says so. Unset takes
    /// <c>JobsOptions.Retention</c> at the next deploy. <c>"never"</c> keeps the job 2,147,483,647 seconds, about 68 years.
    /// </summary>
    public string? Retention { get; init; }

    /// <summary>
    /// Which per-job <c>events</c> are recorded: <c>Audit</c>, the framework default when left unset, records every
    /// one, and <c>Failures</c> records the failures, the successes that answer them, an operator's changes to the
    /// job and its schedules, and what an enabled alert profile reads. A job on a schedule faster than
    /// once a minute states it, or the build warns (ACTA0108).
    /// </summary>
    public EventRecording EventRecording { get; init; } = EventRecording.Audit;

    /// <summary>
    /// Whether jobs of this definition must, may, or must not carry a tenant. Persisted on the
    /// definition and enforced at the enqueue boundary in the database: <c>Required</c> rejects a
    /// tenant-less enqueue (explicit TenantName or parent inheritance both satisfy it), and
    /// <c>Forbidden</c> rejects an explicit TenantName and suppresses parent inheritance.
    /// </summary>
    public TenantRequirement TenantRequirement { get; init; } = TenantRequirement.Optional;

    /// <summary>
    /// Kebab-case payload format applied to both this Job's input and result bytes. Built-in formats
    /// are <c>"json"</c> and <c>"bytes"</c>; operator-supplied formats use their
    /// <see cref="JobPayloadFormatDeclarationAttribute.Name"/>. Mutually exclusive with
    /// <see cref="InputFormat"/> and <see cref="ResultFormat"/>. Null means the generator infers each
    /// side from its CLR shape. On a void-returning handler it applies to the input only.
    /// </summary>
    public string? Format { get; init; }

    /// <summary>
    /// Kebab-case payload format for this Job's input bytes only. Same naming rules as
    /// <see cref="Format"/>; null infers it from the input shape (Bytes for <c>byte[]</c> and
    /// <c>ReadOnlyMemory&lt;byte&gt;</c>, Json for everything else, scalars included).
    /// </summary>
    public string? InputFormat { get; init; }

    /// <summary>
    /// Kebab-case payload format for the handler's result bytes only. Same naming rules as
    /// <see cref="Format"/>; null infers it from the return type (Bytes for <c>byte[]</c> and
    /// <c>ReadOnlyMemory&lt;byte&gt;</c>, Json for everything else, scalars included). Has no effect on
    /// void-returning handlers.
    /// </summary>
    public string? ResultFormat { get; init; }

    /// <summary>
    /// Which failures raise an alert by themselves. The default, <c>OnFailure</c>, alerts on every failed or orphaned
    /// attempt, with repeats collapsed onto the job's one open incident. <c>OnFinalFailure</c> alerts only when the job
    /// fails for good, and <c>Info</c> does so at low severity; <c>Critical</c> alerts as <c>OnFailure</c> at critical
    /// severity, and <c>None</c> raises none. An alert a handler raises is created under every profile.
    /// </summary>
    public AlertProfile AlertProfile { get; init; } = AlertProfile.OnFailure;

    /// <summary>
    /// What happens to a scheduled definition's schedules when a firing fails for good (its attempts are
    /// spent, or an exception is not retryable). <c>Continue</c>, the default, leaves them scheduled, so the
    /// next occurrence fires; <c>Pause</c> pauses every schedule of the definition with a pause
    /// message until an operator resumes them. Code-owned, with no operator override.
    /// </summary>
    public FiringFailurePolicy FiringFailurePolicy { get; init; } = FiringFailurePolicy.Continue;

    /// <summary>
    /// How a schedule delivers this definition's work: <c>PerOccurrence</c> (the default), a fresh
    /// <see cref="JobKind.Occurrence"/> root per admitted occurrence with its own state, retries, and retention;
    /// <c>Permanent</c>, one permanent job the schedules fire again and again. Immutable once registered.
    /// </summary>
    public ScheduledDelivery ScheduledDelivery { get; init; } = ScheduledDelivery.PerOccurrence;

    /// <summary>
    /// Operator-stable alert channel name to which this Job's alerts route.
    /// </summary>
    public string? AlertChannelName { get; init; }

    /// <summary>
    /// Runbook URL surfaced on alerts and the operator dashboard.
    /// </summary>
    public string? RunbookUrl { get; init; }

    /// <summary>Human display label surfaced on the operator dashboard; falls back to the job name.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Operator-facing description of what the job does.</summary>
    public string? Description { get; init; }
}
