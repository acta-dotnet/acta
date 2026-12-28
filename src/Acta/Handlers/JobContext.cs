using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Acta;

/// <summary>
/// Handler-facing per-attempt context (<c>ctx</c>): the job's identity, the per-attempt cancellation token, and the
/// durable operations (progress, variables, sleeps, signals, children, steps, locks, alerts, notes). Acta supplies
/// it and no application derives from it; a test drives a handler through the <c>Acta.Testing</c> host. Steps and
/// signals are durable and replay-safe, and timers suspend the job budget-neutrally.
/// </summary>
public abstract partial class JobContext
{
    private protected JobContext() { }

    /// <summary>The job's numeric id, the database's <c>job.id</c>: the debug path. <see cref="JobRef"/> is its public identity.</summary>
    public abstract long JobId { get; }

    /// <summary>Owning <c>JobNamespace</c> (kebab).</summary>
    public abstract string JobNamespace { get; }

    /// <summary>
    /// Owning <c>JobNamespace</c> id: the DB-assigned numeric id, not the kebab
    /// <see cref="JobNamespace"/> name. Used by system jobs that invoke namespace-scoped routines.
    /// </summary>
    public abstract int NamespaceId { get; }

    /// <summary>
    /// Optional tenant this Job is <em>about</em>: the DB-assigned <c>tenants</c> id resolved from the
    /// enqueue <c>TenantName</c>, or <c>null</c> when the Job has no tenant (including system Jobs).
    /// Inherited from the parent on child Jobs unless the child supplied its own tenant. Read-only scope
    /// for handler branching; it is not a claim or scheduling key.
    /// </summary>
    public virtual int? TenantId => null;

    /// <summary>
    /// External tenant name of <see cref="TenantId"/> (the enqueue <c>TenantName</c>, a folded kebab-case name), or
    /// <c>null</c> when the Job has no tenant. Resolved once per distinct tenant per process and
    /// cached; the authoritative identity for tenant-aware application services during execution.
    /// </summary>
    public virtual string? TenantName => null;

    /// <summary>Descriptor name (kebab).</summary>
    public abstract string JobName { get; }

    /// <summary>
    /// The job's public reference. A database with no ledger name prints it bare. On a named ledger it is the job's
    /// address, so a name or a key built from it there takes <see cref="Acta.JobRef.Bare"/>. Default
    /// <c>default(JobRef)</c> for test contexts that do not set it.
    /// </summary>
    public virtual JobRef JobRef => default;

    /// <summary>
    /// The attempt's one cancellation token, the handler's <c>ct</c>; cancels on an external cancel, host shutdown,
    /// descriptor <c>ExecutionTimeout</c>, a lost lease or lock hold, or a write refused because another execution holds the
    /// job. Every call on this context is cancelled with it and none takes a token; a step body, a lock action and
    /// a variable factory use it too.
    /// </summary>
    public abstract CancellationToken CancellationToken { get; }

    /// <summary>
    /// The schedules that admitted this firing, ordered by name, each with the nominal occurrence it selected: frozen at
    /// admission, so every retry, reclaim, and resumed wait of the firing sees the same list. Empty for an ordinary job
    /// and for a firing an operator triggered by hand.
    /// </summary>
    public virtual IReadOnlyList<TriggeringSchedule> TriggeringSchedules => [];

    /// <summary>
    /// The durable id of the firing this execution belongs to, the same across its retries and reclaims; null for an
    /// ordinary job. Not an idempotency key for external effects, which take <see cref="StepContext.IdempotencyKey"/>. A
    /// UUIDv7, so its hex starts with its timestamp: in a name segment, prefix a letter (<c>$"plan.f{ctx.FiringId:N}"</c>).
    /// </summary>
    public virtual Guid? FiringId => null;

    /// <summary>
    /// Which execution this is: <c>1</c> on the first, incrementing on every claim: a retry, a resume after a wait, a
    /// firing of a permanent job, a reclaim, and one that a full concurrency key or a rate limit turned away before the
    /// handler ran. The ledger records it as <c>execution_number</c>, so <c>(JobId, ExecutionNumber)</c> identifies this
    /// execution in the timeline. It changes on every retry, so an external call's idempotency key is the step's
    /// <see cref="StepContext.IdempotencyKey"/> or one from the business operation. The number for retries is
    /// <see cref="FailureCount"/>. Defaults to <c>1</c> for test contexts that do not set it.
    /// </summary>
    public virtual long ExecutionNumber => 1;

    /// <summary>
    /// How many failures the job's retry budget was charged before this execution: the number for retries. An attempt that
    /// was retried because it threw, timed out or lost its worker counts one. A wait, a sleep, a reschedule, a pause and a
    /// claim that a full concurrency key or a rate limit turned away count none, so a job that only polls stays at <c>0</c>.
    /// A restart and a permanent job's next firing set it back to <c>0</c>. Whether a failure of this execution would end
    /// the job is <see cref="IsLastAttempt"/>. Defaults to <c>0</c> for test contexts that do not set it.
    /// </summary>
    public virtual int FailureCount => 0;

    /// <summary>
    /// Whether a retryable failure of this attempt would end the job for good, or a permanent job's current firing, whose
    /// next firing has a fresh budget: the charged failures leave no <c>MaxAttempts</c> for a retry, or its backoff would pass
    /// a <c>Strict</c> deadline, which the completion reads again, so near the deadline the answer can change before it lands.
    /// Counts charged failures, never <see cref="ExecutionNumber"/>. A compensating catch filters on <see cref="EndsJob"/>, which
    /// also takes the exceptions that end the job on any attempt. Best effort: a crash or a lost lease on the last attempt skips
    /// the catch. False in test contexts.
    /// </summary>
    public virtual bool IsLastAttempt => false;

    /// <summary>
    /// The <c>workers</c> row id of the worker process running this attempt, for log correlation and
    /// for a handler that wants to stamp its own execution into a note. <c>0</c> when no worker owns
    /// the context, which is the case only in test contexts. Not an affinity handle: the next attempt
    /// of this job may run on any worker, and nothing in Acta promises otherwise.
    /// </summary>
    public virtual int WorkerId => 0;

    /// <summary>
    /// When the job was created, by the database's clock, in UTC: the same at every execution, and the instant
    /// <see cref="DeadlineAtUtc"/> counts from. A permanent job is one job that every firing runs, so there it is when
    /// that job was first created and not when a firing came due; each of <see cref="TriggeringSchedules"/> carries
    /// that. <c>default</c> when no worker built the context, which is the case only in test contexts.
    /// </summary>
    public virtual DateTime CreatedAtUtc => default;

    /// <summary>
    /// Absolute UTC deadline for the whole job (job creation plus the definition's deadline), or null
    /// when no deadline is configured. Anchored to job creation, so it is stable across retries.
    /// </summary>
    public virtual DateTime? DeadlineAtUtc => null;

    /// <summary>
    /// Whether the job is past its deadline now. False when no deadline is configured.
    /// </summary>
    public bool IsOverdue => DeadlineAtUtc is { } due && due <= DeadlineNowUtc;

    /// <summary>
    /// Time remaining until the deadline; negative when overdue, null when no deadline is configured.
    /// </summary>
    public TimeSpan? TimeUntilDeadline => DeadlineAtUtc is { } due ? due - DeadlineNowUtc : null;

    /// <summary>The instant the deadline is judged at: the host's clock, for a context no worker built.</summary>
    private protected virtual DateTime DeadlineNowUtc => DateTime.UtcNow;

    /// <summary>
    /// Whether <paramref name="exception"/>, left uncaught, ends this job with no further attempt: <see cref="FailAsync"/>
    /// or <see cref="CancelAsync"/>, an expired wait, an interrupted or failed step, a non-retryable exception, one that wraps
    /// this attempt's own control-flow exception, or any other error on the last attempt (<see cref="IsLastAttempt"/>). False
    /// for a wait, sleep, reschedule or pause, which end only the attempt, for an exception of a cancelled attempt, where a
    /// compensation step could not run, and for any exception once another execution holds the job. A catch that compensates
    /// filters on it: <c>catch (Exception ex) when (ctx.EndsJob(ex)) { ...; throw; }</c>.
    /// </summary>
    public bool EndsJob(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception switch
        {
            _ when IsFenced => false,
            StepInterruptedException => true,
            JobControlException control when Threw(control) => control is HandlerFailException or HandlerCancelException,
            ExecutionFencedException => false,
            OperationCanceledException when CancellationToken.IsCancellationRequested => false,
            StepOwnershipLostException => IsLastAttempt,
            _ => IsNonRetryable(exception) || WrappedControl(exception) is not null || IsLastAttempt,
        };
    }

    /// <summary>
    /// Whether a write of this attempt was refused because another execution holds the job: the worker then writes no
    /// completion for it, so nothing it throws ends the job.
    /// </summary>
    private protected virtual bool IsFenced => false;

    /// <summary>
    /// Whether <paramref name="exception"/> ends the job on any attempt: Acta's built-in list, to which the runtime context
    /// adds the host's <c>DoNotRetry</c> types.
    /// </summary>
    private protected virtual bool IsNonRetryable(Exception exception) => NonRetryableExceptions.IsBuiltIn(exception);

    private JobControlException? _thrownControl;

    /// <summary>
    /// The first control-flow exception a call on this context threw in the attempt, the first even when calls run
    /// concurrently. The call ended the attempt, so a handler that returns normally after it swallowed it, and the worker
    /// fails that attempt.
    /// </summary>
    internal JobControlException? ThrownControl => Volatile.Read(ref _thrownControl);

    private readonly object _attempt = new();

    /// <summary>
    /// Whether a call on this context threw <paramref name="exception"/> to end the attempt. Only then is it control flow
    /// here: another attempt's control, kept and thrown again, is an error like any other.
    /// </summary>
    internal bool Threw(Exception exception) => exception is JobControlException control && ReferenceEquals(control.Attempt, _attempt);

    /// <summary>
    /// The control-flow exception <paramref name="exception"/> wraps, when calls on this context threw every one it
    /// carries: left uncaught, it fails the job at once. An exception that carries the control of another attempt, as the
    /// one a shared circuit breaker keeps can, wraps none of this attempt's.
    /// </summary>
    internal JobControlException? WrappedControl(Exception exception) => NonRetryableExceptions.WrappedControl(exception, _attempt);

    /// <summary>
    /// Marks <paramref name="control"/> as this attempt's, keeps the attempt's first, and hands it back to throw.
    /// </summary>
    private protected TControl Thrown<TControl>(TControl control)
        where TControl : JobControlException
    {
        control.Attempt = _attempt;
        Interlocked.CompareExchange(ref _thrownControl, control, null);
        return control;
    }

    /// <summary>
    /// Re-arms this Job to run again after <paramref name="delay"/> and stops the current attempt without charging the
    /// failure budget; the host computes the due instant as <c>db_now + delay</c>, a delay above zero rounded up to
    /// whole seconds. Throws
    /// <see cref="RescheduleJobException"/> synchronously, so code after the call is unreachable and a forgotten
    /// <c>await</c> still stops the handler; the <see cref="Task"/> return mirrors <see cref="SleepAsync"/>.
    /// </summary>
    [DoesNotReturn]
    public Task RescheduleAsync(TimeSpan delay, string? reasonMessage = null)
    {
        ThrowIfRefused(nameof(RescheduleAsync), suspends: true);
        CancellationToken.ThrowIfCancellationRequested();
        throw Thrown(new RescheduleJobException(delay, reasonMessage));
    }

    /// <summary>
    /// Absolute-instant variant of <see cref="RescheduleAsync"/>: re-arms this Job to run again at
    /// <paramref name="resumeAtUtc"/>. A past instant re-arms as immediately claimable; throw and
    /// budget semantics match <see cref="RescheduleAsync"/>.
    /// </summary>
    [DoesNotReturn]
    public Task RescheduleUntilAsync(DateTimeOffset resumeAtUtc, string? reasonMessage = null)
    {
        ThrowIfRefused(nameof(RescheduleUntilAsync), suspends: true);
        CancellationToken.ThrowIfCancellationRequested();
        throw Thrown(new RescheduleJobException(resumeAtUtc, reasonMessage));
    }

    /// <summary>
    /// Deliberately ends this Job as terminal <c>Failed</c> for a business reason: no retry, failure budget untouched,
    /// unlike a thrown exception, which is recorded as an unhandled failure and retried. Throws
    /// <see cref="HandlerFailException"/> synchronously, so code after the call is unreachable and a forgotten
    /// <c>await</c> still stops the handler; the <see cref="Task"/> return mirrors the other control verbs.
    /// </summary>
    [DoesNotReturn]
    public Task FailAsync(string? reasonMessage = null)
    {
        ThrowIfRefused(nameof(FailAsync));
        CancellationToken.ThrowIfCancellationRequested();
        throw Thrown(new HandlerFailException(reasonMessage));
    }

    /// <summary>
    /// Deliberately ends this Job as terminal <c>Cancelled</c>, a non-failure stop (duplicate,
    /// superseded, not-applicable work). Throws <see cref="HandlerCancelException"/> synchronously; code
    /// after this call in the current attempt is unreachable. The attempt is not retried and the failure
    /// budget is untouched. The cancel cascades recursively to this Job's non-terminal descendant
    /// subtree (descendants land <c>Cancelled</c> with the event reason <c>parent-cancelled</c>).
    /// </summary>
    [DoesNotReturn]
    public Task CancelAsync(string? reasonMessage = null)
    {
        ThrowIfRefused(nameof(CancelAsync));
        CancellationToken.ThrowIfCancellationRequested();
        throw Thrown(new HandlerCancelException(reasonMessage));
    }

    /// <summary>
    /// Deliberately holds this Job in <c>Paused</c> until an external resume (manual review, missing
    /// approval, operator intervention). Throws <see cref="HandlerPauseException"/> synchronously; code
    /// after this call in the current attempt is unreachable. The Job is not retried automatically, and the
    /// failure budget is untouched. Resumes only through <c>IJobs.ResumeAsync</c>. This is an operator-driven hold, not
    /// the framework-managed <c>Suspended</c> a <see cref="WaitSignalAsync(string)"/> produces.
    /// </summary>
    [DoesNotReturn]
    public Task PauseAsync(string? reasonMessage = null)
    {
        ThrowIfRefused(nameof(PauseAsync), suspends: true);
        CancellationToken.ThrowIfCancellationRequested();
        throw Thrown(new HandlerPauseException(reasonMessage));
    }

    /// <summary>
    /// Persists an operator-facing alert from inside the handler, stamped kind <c>Manual</c>, delivery <c>Pending</c>, and
    /// this job's namespace and job, and answers its ref. A non-null <paramref name="deduplicationKey"/> collapses repeats
    /// onto the one unresolved row carrying it (<c>occurrence_count</c>++, content refreshed, sent again only at a higher
    /// severity), whose ref it answers, and opens a fresh row once that one is resolved; a null key always inserts. A null <paramref name="channelName"/> routes
    /// to the <c>default</c> channel. Title and message are capped to column width. Throws <see cref="ArgumentException"/>
    /// for an unspecified severity and for a key starting with <c>sys.</c> or <c>auto:</c>, which Acta's alerts hold.
    /// </summary>
    public async Task<AlertRef> AlertAsync(
        string title,
        string message,
        AlertSeverity severityCode = AlertSeverity.Warning,
        string? channelName = null,
        string? deduplicationKey = null
    )
    {
        ThrowIfRefused(nameof(AlertAsync));
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (severityCode == AlertSeverity.Unspecified || !Enum.IsDefined(severityCode))
        {
            throw new ArgumentException($"Alert severity {severityCode:D} is not a specified severity.", nameof(severityCode));
        }

        if (deduplicationKey is not null)
        {
            deduplicationKey = RequireOrdinaryKey(deduplicationKey);
        }

        if (channelName is not null)
        {
            channelName = NameSyntax.Canonicalize(channelName, nameof(channelName), maxLength: NameSyntax.ExtendedMaxLength);
        }

        return await RaiseAlertCoreAsync(AlertKind.Manual, severityCode, title, message, channelName, deduplicationKey, CancellationToken);
    }

    /// <summary>
    /// <see cref="AlertAsync"/> for a condition a system job watches and resolves itself, stamped kind <c>Condition</c>:
    /// the alert is sent again on the reminder interval while it is open, and no recovery of the job closes it.
    /// </summary>
    internal Task<AlertRef> AlertConditionAsync(
        string title,
        string message,
        AlertSeverity severityCode,
        string? channelName,
        string deduplicationKey
    ) => RaiseAlertCoreAsync(AlertKind.Condition, severityCode, title, message, channelName, deduplicationKey, CancellationToken);

    /// <summary>
    /// Subclass sink: persist the alert and answer its ref. Bounded text fields are truncated to their column widths and
    /// the deduplication key is normalized in the concrete implementation.
    /// </summary>
    private protected abstract Task<AlertRef> RaiseAlertCoreAsync(
        AlertKind kindCode,
        AlertSeverity severityCode,
        string title,
        string message,
        string? channelName,
        string? deduplicationKey,
        CancellationToken ct
    );

    /// <summary>
    /// Resolves the open alert holding <paramref name="deduplicationKey"/> in this job's namespace, whichever job opened
    /// that incident, and answers whether one was open; its <c>alert.resolved</c> event names this job's ref as the actor and
    /// carries <paramref name="reasonMessage"/>, why the incident is over, in its message. Once it is resolved a replayed
    /// <see cref="AlertAsync"/> on the key opens a new incident, so raise and resolve each in a step. Throws
    /// <see cref="ArgumentException"/> for a key starting with <c>sys.</c> or <c>auto:</c>, which Acta's own alerts hold.
    /// </summary>
    public async Task<bool> ResolveAlertAsync(string deduplicationKey, string? reasonMessage = null)
    {
        ThrowIfRefused(nameof(ResolveAlertAsync));
        return await ResolveAlertCoreAsync(RequireOrdinaryKey(deduplicationKey), reasonMessage, CancellationToken);
    }

    /// <summary><see cref="ResolveAlertAsync"/> for a key Acta's own job holds, which the public method refuses.</summary>
    internal async Task<bool> ResolveAlertConditionAsync(string deduplicationKey, string? reasonMessage = null) =>
        await ResolveAlertCoreAsync(
            KeySyntax.Canonicalize(deduplicationKey, nameof(deduplicationKey), ActaTextLimits.AlertDeduplicationKey),
            reasonMessage,
            CancellationToken
        );

    private static string RequireOrdinaryKey(string deduplicationKey)
    {
        var canonical = KeySyntax.Canonicalize(deduplicationKey, nameof(deduplicationKey), ActaTextLimits.AlertDeduplicationKey);
        if (canonical.StartsWith("sys.", StringComparison.Ordinal) || canonical.StartsWith("auto:", StringComparison.Ordinal))
        {
            throw new ArgumentException("Keys starting with 'sys.' or 'auto:' belong to Acta's own alerts.", nameof(deduplicationKey));
        }

        return canonical;
    }

    /// <summary>Subclass sink: resolve the namespace's open alert holding the canonical key, if one is open.</summary>
    private protected abstract Task<bool> ResolveAlertCoreAsync(string deduplicationKey, string? reasonMessage, CancellationToken ct);

    /// <summary>
    /// Writes an application-authored note onto this job's timeline, beside the framework's own events rather than in
    /// a log sink not joined to the job row. Annotation, not logging: use <c>ILogger</c> for volume. A note is written
    /// each time this line runs, so one before a wait or a sleep is written again when the job resumes: put it in a
    /// step, or after the last wait. Notes ignore <c>EventRecording</c>, since dropping an explicit call would be data
    /// loss. A note is the one event an application writes itself and the runtime never emits, so an application can
    /// annotate the job's history but never forge an attempt's outcome.
    /// </summary>
    public async Task NoteAsync(string message)
    {
        ThrowIfRefused(nameof(NoteAsync));
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        // The note stays the only event code an application can write: a second one would let it forge an outcome.
        await WriteNoteCoreAsync<object>(message, null, CancellationToken);
    }

    /// <inheritdoc cref="NoteAsync(string)"/>
    /// <param name="message">The note line; truncated to the event message column width.</param>
    /// <param name="detail">
    /// Structured context, stored as JSON. Bounded by <c>JobsOptions.Advanced.MaxInlinePayloadBytes</c>, the
    /// same cap as every other caller-controlled write, and a payload past it throws
    /// <see cref="PayloadTooLargeException"/> rather than truncating or surfacing a driver error.
    /// </param>
    public async Task NoteAsync<T>(string message, T detail)
        where T : notnull
    {
        ThrowIfRefused(nameof(NoteAsync));
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentNullException.ThrowIfNull(detail);
        await WriteNoteCoreAsync(message, detail, CancellationToken);
    }

    /// <summary>Refuses a token passed to a note, which would otherwise be taken for the note's detail.</summary>
    [Obsolete("A ctx call takes no token: drop the last argument.", error: true)]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Task NoteAsync(string message, CancellationToken ct)
    {
        ThrowIfRefused(nameof(NoteAsync));
        return NoteAsync(message);
    }

    /// <summary>
    /// Subclass sink: append the note as a <c>job.note-recorded</c> event. Generic so the subclass serializes
    /// through its payload serializer and source-generated JSON is honored under Native AOT. The
    /// message is truncated to the column width in the concrete implementation.
    /// </summary>
    private protected abstract Task WriteNoteCoreAsync<T>(string message, T? detail, CancellationToken ct);
}
