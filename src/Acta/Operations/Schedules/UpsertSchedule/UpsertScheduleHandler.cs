using System.Text;
using Cronos;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// <see cref="ISchedules.UpsertAsync(ScheduleLookup, UpsertScheduleRequest, CancellationToken)"/>: validates caller
/// inputs eagerly, acquires the namespace exclusive schedule lock in one transaction via
/// <see cref="GetScheduleUpsertTargetHandler"/>, checks definition/delivery/origin/tenant/input/calendar rules, computes
/// the timing fingerprint and next occurrence, writes the schedule and its state atomically, and wakes admission.
/// </summary>
internal sealed class UpsertScheduleHandler(
    GetScheduleUpsertTargetHandler getScheduleUpsertTarget,
    CalendarsOperations calendars,
    IDbSession session,
    WorkerWakeupPublisher wakeup,
    IOptions<JobsOptions> options
)
{
    private const int MaxExpressionLength = 128;
    private const int MaxTimeZoneIdLength = 128;
    private const int MaxDescriptionLength = 512;

    private readonly int _maxInlinePayloadBytes = options.Value.Advanced.MaxInlinePayloadBytes;

    public async Task<UpsertScheduleResponse> HandleAsync(UpsertScheduleCommand command, CancellationToken ct)
    {
        var validated = Validate(command.Schedule, command.Request, _maxInlinePayloadBytes);

        var response = await session.RunInTransactionAsync(
            async (tx, token) =>
            {
                var target = await getScheduleUpsertTarget.HandleAsync(
                    new GetScheduleUpsertTargetQuery(
                        validated.JobNamespace,
                        validated.JobName,
                        validated.ScheduleName,
                        validated.TenantName,
                        tx
                    ),
                    token
                );
                if (
                    target is null
                    || target.DefinitionId is not { } definitionId
                    || target.DefinitionStatus == DefinitionStatusCode.Retired
                )
                {
                    return NotFound();
                }

                if (target.NamespaceStatus != NamespaceStatusCode.Active)
                {
                    return Rejected($"Namespace '{validated.JobNamespace}' is suspended.");
                }

                if (target.LaneName is not null)
                {
                    return Rejected($"Job '{validated.JobName}' declares a lane; laned definitions cannot have recurring schedules.");
                }

                if (target.ScheduleId is not null && target.ScheduleOrigin != ScheduleOriginCode.Dynamic)
                {
                    return Rejected(
                        $"Schedule '{validated.ScheduleName}' on '{validated.JobNamespace}/{validated.JobName}' is declared in code and cannot be modified at runtime."
                    );
                }

                var delivery = target.ScheduledDelivery!.Value;
                var defInputFormatId = target.DefinitionInputFormatId!.Value;
                var defaultInputFormatId = target.DefaultInputFormatId!.Value;

                byte? storedInputFormatId = null;
                byte[]? storedInputBytes = null;

                if (delivery == ScheduledDeliveryCode.Permanent)
                {
                    if (target.TenantRequirement == TenantRequirementCode.Required)
                    {
                        return Rejected(
                            $"Job '{validated.JobName}' requires a tenant, which cannot be paired with Permanent scheduled delivery."
                        );
                    }
                    if (validated.TenantName is not null)
                    {
                        return Rejected("Permanent schedules cannot carry a per-schedule tenant.");
                    }
                    if (validated.Input is not null)
                    {
                        return Rejected("Permanent schedules cannot carry a per-schedule input.");
                    }
                    if (validated.MaxOutstanding != 1)
                    {
                        return Rejected("Permanent schedules require MaxOutstanding = 1.");
                    }
                    if (target.DeadlineSeconds is > 0)
                    {
                        return Rejected("Permanent schedules cannot be added to a definition with a deadline.");
                    }
                    if (defInputFormatId != 0 && defaultInputFormatId == 0)
                    {
                        return Rejected(
                            $"Job '{validated.JobName}' takes an input and declares no default input, so a Permanent schedule cannot be created."
                        );
                    }
                }
                else
                {
                    var tenantReq = target.TenantRequirement!.Value;
                    if (tenantReq == TenantRequirementCode.Required && validated.TenantName is null)
                    {
                        return Rejected($"Job '{validated.JobName}' requires a tenant.");
                    }
                    if (tenantReq == TenantRequirementCode.Forbidden && validated.TenantName is not null)
                    {
                        return Rejected($"Job '{validated.JobName}' forbids a tenant.");
                    }
                    if (validated.TenantName is not null)
                    {
                        if (target.TenantStatus is null)
                        {
                            return Rejected($"Tenant '{validated.TenantName}' does not exist.");
                        }
                        if (target.TenantStatus != TenantStatusCode.Active)
                        {
                            return Rejected($"Tenant '{validated.TenantName}' is suspended.");
                        }
                    }

                    if (validated.Input is { } payload)
                    {
                        if (defInputFormatId == 0 && !payload.IsNone)
                        {
                            return Rejected($"Job '{validated.JobName}' takes no input.");
                        }
                        if (defInputFormatId != 0 && payload.Format.Id != defInputFormatId)
                        {
                            return Rejected($"Job '{validated.JobName}' expects input format {defInputFormatId}, not {payload.Format.Id}.");
                        }
                        storedInputFormatId = payload.Format.Id;
                        storedInputBytes = payload.IsNone ? null : payload.Data.ToArray();
                    }
                    else if (defInputFormatId != 0 && defaultInputFormatId == 0)
                    {
                        return Rejected($"Job '{validated.JobName}' requires an input because its definition declares no default input.");
                    }
                }

                var nowUtc = DateTime.SpecifyKind(target.NowUtc, DateTimeKind.Utc);
                var firstAnchor = new DateTime(nowUtc.Ticks - nowUtc.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
                DateTime? anchor =
                    validated.ExpressionKind != ScheduleExpressionKindCode.Interval
                        ? null
                        : validated.StartAtUtc
                            ?? (
                                target.ScheduleId is not null && target.ExpressionKind == ScheduleExpressionKindCode.Interval
                                    ? AsUtc(target.IntervalAnchorAtUtc) ?? firstAnchor
                                    : firstAnchor
                            );

                var timing = new ScheduleTiming(
                    validated.Expression,
                    validated.ExpressionKind,
                    validated.TimeZoneId,
                    anchor,
                    validated.Availability,
                    validated.StartAtUtc,
                    validated.EndBeforeUtc
                );

                var resolve = await calendars.PreloadAsync(target.NamespaceId, timing.CalendarNames(), tx, token);
                var source = resolve(timing);
                var problems = source.Problems().ToList();
                if (problems.Count > 0)
                {
                    return Rejected(string.Join(" ", problems));
                }

                var fingerprint = TimingFingerprint.Compute(timing);
                var isNew = target.ScheduleId is null;
                var retime = isNew || !string.Equals(target.TimingFingerprint, fingerprint, StringComparison.Ordinal);

                DateTime? nextOccurrence;
                try
                {
                    var boundSource = source.Bound();
                    nextOccurrence = retime ? NextOccurrenceCalculator.Next(boundSource, nowUtc) : AsUtc(target.NextOccurrenceAtUtc);
                }
                catch (Exception ex) when (ex is InvalidOperationException or CalendarUnavailableException)
                {
                    return Rejected(ex.Message);
                }

                var wakeParked =
                    !isNew
                    && !retime
                    && target.ScheduleStatus == ScheduleStatusCode.Active
                    && target.EvaluationStatus
                        is ScheduleEvaluationStatusCode.WaitingForCapacity
                            or ScheduleEvaluationStatusCode.JobUnavailable
                    && (
                        target.MaxOutstanding != validated.MaxOutstanding
                        || target.FullBehavior != validated.FullBehavior
                        || target.ExpireAfterSeconds != validated.ExpireAfterSeconds
                        || target.ExpireAction != validated.ExpireAction
                    );

                var slotRef = JobRef.New().Value;
                var upsertedDetails = EventDetails.Write(("schedule", validated.ScheduleName), ("created", isNew ? "true" : "false"));
                var retimedDetails = retime && !isNew ? ScheduleControl.Details(validated.ScheduleName) : null;

                var rows = await session.ExecuteInTransactionAsync(
                    tx,
                    new StoreCommand("UpsertSchedule"),
                    cmd =>
                    {
                        cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceId, target.NamespaceId);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.DefinitionId, definitionId);
                        cmd.Add(session.Dialect, ActaSchema.Definition.ScheduledDeliveryCode, delivery);
                        cmd.Add(session.Dialect, ActaSchema.Sql.SlotJobRef, slotRef);
                        cmd.Add(session.Dialect, ActaSchema.Sql.ExistingScheduleId, target.ScheduleId);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.ScheduleName, validated.ScheduleName);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.Expression, validated.Expression);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.TimeZoneId, validated.TimeZoneId);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.ExpressionKindCode, validated.ExpressionKind);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.MisfireStrategyCode, validated.MisfireStrategy);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.IntervalAnchorAtUtc, anchor);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.TimingFingerprint, fingerprint);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.MaxOutstanding, validated.MaxOutstanding);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.FullBehaviorCode, validated.FullBehavior);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.ExpireAfterSeconds, validated.ExpireAfterSeconds);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.ExpireActionCode, validated.ExpireAction);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.AvailabilityCalendarName, validated.Availability);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.StartAtUtc, validated.StartAtUtc);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.EndBeforeUtc, validated.EndBeforeUtc);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.Description, validated.Description);
                        cmd.Add(session.Dialect, ActaSchema.Tenant.TenantName, validated.TenantName);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.InputFormatId, storedInputFormatId);
                        cmd.Add(session.Dialect, ActaSchema.Schedule.Input, storedInputBytes);
                        cmd.Add(session.Dialect, ActaSchema.ScheduleState.NextOccurrenceAtUtc, nextOccurrence);
                        cmd.Add(session.Dialect, ActaSchema.Sql.RetimeSchedule, retime && !isNew);
                        cmd.Add(session.Dialect, ActaSchema.Sql.WakeParkedSchedule, wakeParked);
                        cmd.Add(session.Dialect, ActaSchema.Sql.RetimedDetails, retimedDetails);
                        cmd.AddEventFields(
                            session.Dialect,
                            validated.ReasonMessage.Truncate(ActaTextLimits.EventMessage),
                            JobControlActor.Operator(command.Actor),
                            upsertedDetails
                        );
                    },
                    DbProjectionResolver.Resolve<UpsertScheduleRow>(),
                    token
                );

                var saved = rows[0];
                if (saved.Action == ControlAction.Rejected)
                {
                    return Rejected($"Tenant '{validated.TenantName}' is suspended or does not exist.");
                }
                return new UpsertScheduleResponse(
                    saved.Action,
                    Created: saved.Action == ControlAction.Applied && isNew,
                    saved.Status,
                    saved.PausedUntilUtc,
                    saved.NextOccurrenceAtUtc,
                    saved.Version
                );
            },
            commit: static r => r.Action == ControlAction.Applied,
            ct
        );

        await JobControl.WakeWorkersIfAsync(wakeup, response.Action == ControlAction.Applied, ct);
        return response;
    }

    private static UpsertScheduleResponse NotFound() => new(ControlAction.NotFound, false, null, null, null, null);

    private static UpsertScheduleResponse Rejected(string reason) => new(ControlAction.Rejected, false, null, null, null, null, reason);

    private static DateTime? AsUtc(DateTime? value) => value is { } dt ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : null;

    private static UpsertScheduleValidated Validate(ScheduleLookup schedule, UpsertScheduleRequest request, int maxInlinePayloadBytes)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(request);

        var jobNamespace = NameSyntax.Canonicalize(schedule.JobNamespace, nameof(schedule.JobNamespace), reserveSystem: true);
        var jobName = NameSyntax.Canonicalize(
            schedule.JobName,
            nameof(schedule.JobName),
            NameSyntax.ExtendedMaxLength,
            reserveSystem: true
        );
        var scheduleName = NameSyntax.Canonicalize(
            schedule.ScheduleName,
            nameof(schedule.ScheduleName),
            NameSyntax.ExtendedMaxLength,
            reserveSystem: true
        );

        var hasExpression = !string.IsNullOrWhiteSpace(request.Expression);
        var hasCalendar = !string.IsNullOrWhiteSpace(request.Calendar);
        if (hasExpression == hasCalendar)
        {
            throw new ArgumentException("Specify exactly one of Expression or Calendar.", nameof(request));
        }

        string expression;
        ScheduleExpressionKindCode expressionKind;
        if (hasCalendar)
        {
            expression = NameSyntax.Canonicalize(
                request.Calendar!,
                nameof(request.Calendar),
                NameSyntax.ExtendedMaxLength,
                reserveSystem: true
            );
            expressionKind = ScheduleExpressionKindCode.Calendar;
        }
        else
        {
            expression = request.Expression!.Trim();
            if (expression.Length > MaxExpressionLength)
            {
                throw new ArgumentException($"Expression must not exceed {MaxExpressionLength} characters.", nameof(request));
            }
            if (!Ascii.IsValid(expression))
            {
                throw new ArgumentException("Expression must contain ASCII characters only.", nameof(request));
            }

            expressionKind =
                expression.IndexOf(' ', StringComparison.Ordinal) < 0 && (expression[0] is 'P' or 'p' || char.IsDigit(expression[0]))
                    ? ScheduleExpressionKindCode.Interval
                    : ScheduleExpressionKindCode.Cron;

            if (expressionKind == ScheduleExpressionKindCode.Interval)
            {
                TimeSpan span;
                try
                {
                    span = NextOccurrenceCalculator.ParseInterval(expression);
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
                {
                    throw new ArgumentException($"Interval '{expression}' is invalid: {ex.Message}", nameof(request), ex);
                }
                if (span < TimeSpan.FromSeconds(1))
                {
                    throw new ArgumentException($"Interval '{expression}' must be at least 1 second.", nameof(request));
                }
            }
            else
            {
                try
                {
                    _ = NextOccurrenceCalculator.ParseCron(expression);
                }
                catch (CronFormatException ex)
                {
                    throw new ArgumentException($"Cron expression '{expression}' is invalid: {ex.Message}", nameof(request), ex);
                }
            }
        }

        string? availability = null;
        if (!string.IsNullOrWhiteSpace(request.Availability))
        {
            availability = NameSyntax.Canonicalize(
                request.Availability,
                nameof(request.Availability),
                NameSyntax.ExtendedMaxLength,
                reserveSystem: true
            );
        }

        var timeZone = string.IsNullOrWhiteSpace(request.TimeZoneId) ? "UTC" : request.TimeZoneId.Trim();
        if (timeZone.Length > MaxTimeZoneIdLength || !Ascii.IsValid(timeZone))
        {
            throw new ArgumentException(
                $"TimeZoneId '{timeZone}' must be ASCII and at most {MaxTimeZoneIdLength} characters.",
                nameof(request)
            );
        }
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out _))
        {
            throw new ArgumentException($"TimeZoneId '{timeZone}' does not resolve on this host.", nameof(request));
        }

        if (!request.MisfireStrategy.IsSpecified)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.MisfireStrategy, "MisfireStrategy must be a defined value.");
        }
        if (request.MaxOutstanding < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.MaxOutstanding, "MaxOutstanding must be at least 1.");
        }
        if (!request.FullBehavior.IsSpecified)
        {
            throw new ArgumentOutOfRangeException(nameof(request), request.FullBehavior, "FullBehavior must be a defined value.");
        }

        int? expireAfterSeconds = null;
        ScheduleExpireActionCode? expireAction = null;
        if (request.ExpireAfter is not null || request.ExpireAction is not null)
        {
            if (request.ExpireAfter is not { } expireAfter || request.ExpireAction is not { } action)
            {
                throw new ArgumentException("ExpireAfter and ExpireAction must be set together.", nameof(request));
            }
            if (expireAfter <= TimeSpan.Zero || expireAfter.Ticks % TimeSpan.TicksPerSecond != 0 || expireAfter.TotalSeconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(request),
                    expireAfter,
                    "ExpireAfter must be a positive whole number of seconds."
                );
            }
            if (!action.IsSpecified)
            {
                throw new ArgumentOutOfRangeException(nameof(request), action, "ExpireAction must be a defined value.");
            }
            expireAfterSeconds = (int)expireAfter.TotalSeconds;
            expireAction = action;
        }

        var startAtUtc = ValidateBound(request.StartAtUtc, nameof(request.StartAtUtc));
        var endBeforeUtc = ValidateBound(request.EndBeforeUtc, nameof(request.EndBeforeUtc));
        if (startAtUtc is { } start && endBeforeUtc is { } end && start >= end)
        {
            throw new ArgumentException("StartAtUtc must be earlier than EndBeforeUtc.", nameof(request));
        }

        if (request.Description is { Length: > MaxDescriptionLength })
        {
            throw new ArgumentException($"Description must not exceed {MaxDescriptionLength} characters.", nameof(request));
        }

        string? tenantName = null;
        if (request.TenantName is not null)
        {
            tenantName = NameSyntax.Canonicalize(
                request.TenantName,
                nameof(request.TenantName),
                NameSyntax.ExtendedMaxLength,
                reserveSystem: true
            );
        }

        if (request.Input is { } payload)
        {
            if (payload.Data.Length > maxInlinePayloadBytes)
            {
                throw new PayloadTooLargeException("upsert schedule", payload.Data.Length, maxInlinePayloadBytes);
            }
            if (payload.IsJsonNull)
            {
                throw new ArgumentException(
                    "A json payload cannot be null; omit Input to inherit the definition default or pass JobPayload.None.",
                    nameof(request)
                );
            }
        }

        return new UpsertScheduleValidated(
            jobNamespace,
            jobName,
            scheduleName,
            expression,
            expressionKind,
            timeZone,
            request.MisfireStrategy,
            request.MaxOutstanding,
            request.FullBehavior,
            expireAfterSeconds,
            expireAction,
            availability,
            startAtUtc,
            endBeforeUtc,
            request.Description,
            tenantName,
            request.Input,
            request.ReasonMessage
        );
    }

    private static DateTime? ValidateBound(DateTimeOffset? value, string paramName)
    {
        if (value is not { } offset)
        {
            return null;
        }
        var utc = offset.UtcDateTime;
        if (utc.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            throw new ArgumentException($"{paramName} must use whole-millisecond precision.", paramName);
        }
        return DateTime.SpecifyKind(utc, DateTimeKind.Utc);
    }

    private sealed class UpsertScheduleValidated
    {
        public readonly string JobNamespace;
        public readonly string JobName;
        public readonly string ScheduleName;
        public readonly string Expression;
        public readonly ScheduleExpressionKindCode ExpressionKind;
        public readonly string TimeZoneId;
        public readonly MisfireStrategyCode MisfireStrategy;
        public readonly int MaxOutstanding;
        public readonly ScheduleFullBehaviorCode FullBehavior;
        public readonly int? ExpireAfterSeconds;
        public readonly ScheduleExpireActionCode? ExpireAction;
        public readonly string? Availability;
        public readonly DateTime? StartAtUtc;
        public readonly DateTime? EndBeforeUtc;
        public readonly string? Description;
        public readonly string? TenantName;
        public readonly JobPayload? Input;
        public readonly string? ReasonMessage;

        public UpsertScheduleValidated(
            string JobNamespace,
            string JobName,
            string ScheduleName,
            string Expression,
            ScheduleExpressionKindCode ExpressionKind,
            string TimeZoneId,
            MisfireStrategyCode MisfireStrategy,
            int MaxOutstanding,
            ScheduleFullBehaviorCode FullBehavior,
            int? ExpireAfterSeconds,
            ScheduleExpireActionCode? ExpireAction,
            string? Availability,
            DateTime? StartAtUtc,
            DateTime? EndBeforeUtc,
            string? Description,
            string? TenantName,
            JobPayload? Input,
            string? ReasonMessage
        )
        {
            this.JobNamespace = JobNamespace;
            this.JobName = JobName;
            this.ScheduleName = ScheduleName;
            this.Expression = Expression;
            this.ExpressionKind = ExpressionKind;
            this.TimeZoneId = TimeZoneId;
            this.MisfireStrategy = MisfireStrategy;
            this.MaxOutstanding = MaxOutstanding;
            this.FullBehavior = FullBehavior;
            this.ExpireAfterSeconds = ExpireAfterSeconds;
            this.ExpireAction = ExpireAction;
            this.Availability = Availability;
            this.StartAtUtc = StartAtUtc;
            this.EndBeforeUtc = EndBeforeUtc;
            this.Description = Description;
            this.TenantName = TenantName;
            this.Input = Input;
            this.ReasonMessage = ReasonMessage;
        }
    }
}

/// <summary>The resulting state row returned by <c>UpsertSchedule</c>.</summary>
[DbProjection(ByName = true)]
internal sealed class UpsertScheduleRow
{
    public readonly ControlAction Action;
    public readonly ScheduleStatusCode? Status;
    public readonly DateTime? PausedUntilUtc;
    public readonly DateTime? NextOccurrenceAtUtc;
    public readonly long? Version;

    public UpsertScheduleRow(
        ControlAction Action,
        ScheduleStatusCode? Status,
        DateTime? PausedUntilUtc,
        DateTime? NextOccurrenceAtUtc,
        long? Version
    )
    {
        this.Action = Action;
        this.Status = Status;
        this.PausedUntilUtc = PausedUntilUtc;
        this.NextOccurrenceAtUtc = NextOccurrenceAtUtc;
        this.Version = Version;
    }
}
