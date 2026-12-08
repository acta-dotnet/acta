using System.Globalization;

namespace Acta;

/// <summary>
/// <see cref="ICalendars.PublishAsync"/>: plans a publication in C# from a snapshot, then applies it atomically. The
/// plan compiles the candidate and resolves each bound schedule's calendars as they stand, retimes every schedule that
/// names the family (its first occurrence after the database clock, from the candidate), and decides the overdue
/// occurrences the old source left undecided: refused, or skipped as an audited range. A fence another
/// writer moved replans. Publishing the current version plans and writes nothing.
/// </summary>
internal sealed class PublishCalendarHandler(
    IDbSession session,
    IActaClock clock,
    GetCalendarPublicationHandler family,
    ListCalendarSchedulesHandler dependents,
    CalendarSources sources
)
{
    /// <summary>Bound schedules one publication retimes at most; a wider fan-out is refused with its size.</summary>
    internal const int MaxDependents = 200;

    private const int MaxReplans = 3;

    public async Task<PublishCalendarResponse> HandleAsync(PublishCalendarCommand command, CancellationToken ct)
    {
        var (jobNamespace, calendarName) = CalendarControl.Names(command.Calendar);
        if (command.CandidateVersion < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(command), command.CandidateVersion, "The candidate is a version of at least 1.");
        }

        if (command.Overdue is not (OverdueDecisionCode.Refuse or OverdueDecisionCode.Skip))
        {
            throw new ArgumentOutOfRangeException(nameof(command), command.Overdue, "The overdue decision is Refuse or Skip.");
        }

        PublishCalendarResponse? last = null;
        for (var attempt = 0; attempt <= MaxReplans; attempt++)
        {
            var publication = await family.HandleAsync(
                new GetCalendarPublicationQuery(jobNamespace, calendarName, command.CandidateVersion),
                ct
            );
            var current = publication.Current;
            var candidate = publication.Candidate;
            if (candidate is null)
            {
                return new PublishCalendarResponse(ControlAction.NotFound, null, [], [], null);
            }

            // The one Published version is the current one, so the call asks for what already holds, whatever it expected.
            if (candidate.Status == CalendarStatusCode.Published)
            {
                return new PublishCalendarResponse(ControlAction.AlreadyInState, candidate.Version, [], [], null);
            }

            if (command.ExpectedCurrentVersion is { } expected && (current?.Version ?? 0) != expected)
            {
                return new PublishCalendarResponse(
                    ControlAction.VersionConflict,
                    current?.Version,
                    [],
                    [],
                    current is null
                        ? "The family has no published version; expect 0."
                        : $"The current published version is {current.Version}, not {expected}."
                );
            }

            if (candidate.Status != CalendarStatusCode.Draft)
            {
                return Rejected($"Version {candidate.Version} is {candidate.Status.Code}; only a draft is published.");
            }

            var bound = (await dependents.HandleAsync(new ListCalendarSchedulesQuery(candidate.NamespaceId, calendarName), ct)).Schedules;
            if (bound.Count > MaxDependents)
            {
                return Rejected($"{bound.Count} schedules bind '{calendarName}'; a publication retimes at most {MaxDependents}.");
            }

            var nowUtc = await clock.GetUtcNowAsync(ct);
            CompiledCalendar compiled;
            try
            {
                compiled = CalendarDefinition.Compile(candidate.Role, candidate.Definition);
            }
            catch (CalendarDefinitionException ex)
            {
                throw new ScheduleEvaluationException(
                    $"Version {candidate.Version} does not compile on this host: {string.Join(" ", ex.Problems)}",
                    ex
                );
            }
            var resolvers = new Dictionary<int, Func<ScheduleTiming, ScheduleSource>>();
            // Only the schedules this publication retimes have their calendars read: one it sets aside may name a
            // calendar this build cannot read either.
            foreach (var ns in bound.Where(Retimes).GroupBy(s => s.NamespaceId))
            {
                resolvers[ns.Key] = await sources.PreloadAsync(ns.Key, ns.SelectMany(s => s.Timing().CalendarNames()), ct);
            }

            var plan = new List<PublishCalendarValues>(bound.Count);
            var retimed = new List<string>(bound.Count);
            var overdue = new List<string>();
            foreach (var s in bound)
            {
                // A schedule set aside keeps its row; the apply still checks it has not moved, as it does every schedule
                // that names the family. An orphaned one's declaration comes back with its definition.
                var unchanged = new PublishCalendarValues(s.ScheduleId, s.ScheduleVersion, s.StateVersion, null, null, null);
                if (!Retimes(s))
                {
                    plan.Add(unchanged);
                    continue;
                }

                var oldSource = resolvers[s.NamespaceId](s.Timing());
                var newSource = Rebind(oldSource, calendarName, compiled);
                DateTime? next;
                string? skipped = null;
                try
                {
                    next = NextOccurrenceCalculator.Next(newSource, nowUtc);
                    if (s.NextOccurrenceAtUtc is { } due && due <= nowUtc)
                    {
                        if (command.Overdue == OverdueDecisionCode.Refuse)
                        {
                            overdue.Add(Path(s));
                            continue;
                        }

                        var through = ScheduleEvaluator.LatestDue(oldSource, DateTime.SpecifyKind(due, DateTimeKind.Utc), nowUtc).Latest;
                        skipped = EventDetails.Text(
                            ("schedule", s.ScheduleName),
                            ("from", EventDetails.Instant(due)),
                            ("through", EventDetails.Instant(through)),
                            ("reason", "retimed")
                        );
                    }
                }
                catch (CalendarUnavailableException)
                {
                    // Its other calendar, or the family before this version, resolves to nothing, so the admitter
                    // already parks it as an evaluation error; the publication leaves it as it is rather than failing
                    // for every bound schedule.
                    plan.Add(unchanged);
                    continue;
                }
                catch (InvalidOperationException ex)
                {
                    // The candidate calendar cannot be evaluated against this bound schedule (for example, availability
                    // windows that never intersect the schedule's fire times); surface the same 422 evaluation failure
                    // as previewCalendar instead of letting an unhandled InvalidOperationException become 500.
                    throw new ScheduleEvaluationException(
                        $"Schedule '{Path(s)}' cannot be evaluated against calendar '{calendarName}' version {candidate.Version}: {ex.Message}",
                        ex
                    );
                }

                retimed.Add(Path(s));
                plan.Add(
                    new PublishCalendarValues(
                        s.ScheduleId,
                        s.ScheduleVersion,
                        s.StateVersion,
                        next,
                        EventDetails.Text(
                            ("schedule", s.ScheduleName),
                            ("calendar", calendarName),
                            ("fromVersion", (current?.Version ?? 0).ToString(CultureInfo.InvariantCulture)),
                            ("toVersion", candidate.Version.ToString(CultureInfo.InvariantCulture))
                        )!,
                        skipped
                    )
                );
            }

            if (overdue.Count > 0)
            {
                return new PublishCalendarResponse(
                    ControlAction.Rejected,
                    current?.Version,
                    [],
                    overdue,
                    $"{overdue.Count} schedule(s) hold undecided overdue occurrences under version {current?.Version ?? 0}; drain them, or publish with the Skip decision."
                );
            }

            var outcome = await session.ExecuteOneAsync(
                new StoreCommand("PublishCalendar"),
                cmd =>
                {
                    cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceId, candidate.NamespaceId);
                    cmd.Add(session.Dialect, ActaSchema.Calendar.CalendarName, calendarName);
                    // The apply fences the current version the plan read, which is the caller's when it named one.
                    cmd.Add(session.Dialect, ActaSchema.Sql.ExpectedCurrentVersion, current?.Version ?? 0);
                    cmd.Add(session.Dialect, ActaSchema.Sql.CandidateVersion, candidate.Version);
                    cmd.AddEventFields(
                        session.Dialect,
                        command.ReasonMessage.Truncate(ActaTextLimits.EventMessage),
                        JobControlActor.Operator(command.Actor),
                        EventDetails.Write(
                            ("calendar", calendarName),
                            ("version", candidate.Version.ToString(CultureInfo.InvariantCulture)),
                            ("fromVersion", (current?.Version ?? 0).ToString(CultureInfo.InvariantCulture)),
                            ("overdue", command.Overdue.Code),
                            ("affected", retimed.Count.ToString(CultureInfo.InvariantCulture))
                        )
                    );
                    session.Dialect.BindPublishCalendar(cmd, plan);
                },
                DbProjectionResolver.Resolve<PublishCalendarRow>(),
                ct
            );
            last = new PublishCalendarResponse(
                outcome.Action,
                outcome.Action == ControlAction.Applied ? candidate.Version : outcome.CurrentVersion,
                outcome.Action == ControlAction.Applied ? retimed : [],
                [],
                outcome.Action == ControlAction.Applied
                    ? null
                    : "Another writer moved the calendar or a bound schedule since the plan was made."
            );
            // The apply answers NotFound when the candidate is no longer the draft the plan read, as when a concurrent call
            // published it, so the plan is made again and answers what the candidate is now.
            if (outcome.Action is not (ControlAction.Rejected or ControlAction.NotFound))
            {
                return last;
            }
        }

        return last!;

        static PublishCalendarResponse Rejected(string reason) => new(ControlAction.Rejected, null, [], [], reason);
    }

    /// <summary>
    /// Whether the publication moves the schedule's cursor: an orphaned schedule has none to move, and one this build
    /// cannot read is a newer build's to retime.
    /// </summary>
    private static bool Retimes(DueSchedule s) => s.Status != ScheduleStatusCode.Orphaned && s.Readable;

    /// <summary>A bound schedule's path, the way <see cref="ScheduleLookup"/> addresses it.</summary>
    private static string Path(DueSchedule s) => $"{s.NamespaceName}/{s.DefinitionName}/{s.ScheduleName}";

    /// <summary>
    /// The source with the candidate in place of the family wherever the timing names <paramref name="calendarName"/> in
    /// the candidate's role; the other calendar stays as it resolved.
    /// </summary>
    private static ScheduleSource Rebind(ScheduleSource source, string calendarName, CompiledCalendar candidate)
    {
        var timing = source.Timing;
        if (candidate.Role == CalendarRoleCode.Occurrence)
        {
            if (timing.ExpressionKind == ScheduleExpressionKindCode.Calendar && timing.Expression == calendarName)
            {
                return source with { Calendar = candidate.Calendar };
            }
        }
        else if (timing.AvailabilityCalendarName == calendarName)
        {
            return source with { Availability = candidate.Availability };
        }

        return source;
    }
}

/// <summary>What the apply answers: the action and the version current when it looked.</summary>
[DbProjection(ByName = true)]
internal sealed class PublishCalendarRow
{
    public readonly ControlAction Action;
    public readonly int? CurrentVersion;

    public PublishCalendarRow(ControlAction Action, int? CurrentVersion)
    {
        this.Action = Action;
        this.CurrentVersion = CurrentVersion;
    }
}
