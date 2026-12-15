using System.Collections.Immutable;
using System.Data.Common;
using System.Text;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// Writes a worker namespace's catalog: collects and validates the system and user descriptors, finds contract drift,
/// upserts the definitions, and reconciles the definition-sourced recurring slots against each definition's effective
/// policy. It holds no worker state.
/// </summary>
internal sealed class CatalogRegistrar(
    DefinitionsOperations definitions,
    SchedulesOperations schedules,
    IJobPayloadSerializerRegistry serializers,
    IOptions<JobsOptions> options,
    CalendarsOperations calendars
)
{
    private readonly DefinitionsOperations _definitions = definitions;
    private readonly SchedulesOperations _schedules = schedules;

    /// <summary>
    /// Registers <paramref name="allDescriptors"/> into the namespace through the deploy's <paramref name="transaction"/>,
    /// every statement on its connection, and answers what the definitions write added and changed with the stored
    /// Active definitions this build does not declare, the payload contracts and durable names it changed, and the
    /// recurring jobs an operator's pause holds. <paramref name="nowUtc"/> is the instant new schedule
    /// cursors are planned from, and <paramref name="deploymentVersion"/> the app version kept on each definition it inserts.
    /// </summary>
    public async Task<(
        RegisterDefinitionsResponse Definitions,
        IReadOnlyList<string> Undeclared,
        IReadOnlyList<ContractDrift> PayloadDrifts,
        IReadOnlyList<DurableNameDrift> NameDrifts,
        IReadOnlyList<string> Paused,
        bool SchedulesChanged
    )> RegisterAsync(
        WorkerRegistration registration,
        int namespaceId,
        ImmutableArray<JobDescriptor> allDescriptors,
        string deploymentVersion,
        DateTime nowUtc,
        DbTransaction transaction,
        CancellationToken ct
    )
    {
        var ns = registration.NamespaceName;

        // Contract drift is read before any catalog write and answered with the rest: the deployer decides on it.
        var storedContracts = (await _definitions.ListDefinitionContractsAsync(namespaceId, transaction, ct)).Contracts;
        ValidateScheduledDelivery(ns, allDescriptors, storedContracts);
        var contractDrifts = ContractDriftDetector.Detect(allDescriptors, storedContracts);
        var resolve = await ValidateCalendarsAsync(ns, namespaceId, allDescriptors, transaction, ct);

        var registered = await _definitions.RegisterDefinitionsAsync(
            new(namespaceId, allDescriptors, storedContracts, deploymentVersion, options.Value.Retention, transaction),
            ct
        );
        var defIds = registered.DefinitionIds;

        // A slot is planned from its definition's effective (override-or-default) policy, read after the upsert from the
        // DB *_effective columns, so an operator override reaches the slot's priority.
        var catalog = (await _definitions.ListDefinitionContractsAsync(namespaceId, transaction, ct)).Contracts;
        var effectiveById = new Dictionary<int, EffectiveJobPolicy>(catalog.Count);
        foreach (var c in catalog)
        {
            effectiveById[c.DefinitionId] = c.Effective;
        }
        var descriptorById = new Dictionary<int, JobDescriptor>(defIds.Count);
        foreach (var descriptor in allDescriptors)
        {
            if (defIds.TryGetValue(descriptor.JobName, out var defId))
            {
                descriptorById[defId] = effectiveById.TryGetValue(defId, out var eff)
                    ? EffectivePolicyOverlay.Apply(descriptor, eff)
                    : descriptor;
            }
        }

        var (paused, schedulesChanged) = await ReconcileSchedulesAsync(ns, namespaceId, descriptorById, nowUtc, resolve, transaction, ct);

        var undeclared = storedContracts
            .Where(s => s.Status == DefinitionStatus.Active && !defIds.ContainsKey(s.DefinitionName))
            .Select(s => s.DefinitionName)
            .Order(StringComparer.Ordinal)
            .ToList();
        return (
            registered,
            undeclared,
            contractDrifts,
            DurableNameDrift.Detect(registered.PreviousManifests, allDescriptors),
            paused,
            schedulesChanged
        );
    }

    /// <summary>
    /// The descriptors a worker registration declares under <paramref name="options"/>, shape-checked: what a deploy
    /// writes and what a worker start looks up. It reads no database.
    /// </summary>
    public static ImmutableArray<JobDescriptor> CollectDescriptors(WorkerRegistration registration, JobsOptions options)
    {
        var ns = registration.NamespaceName;

        // System jobs (e.g. sys.retention) auto-register into every worker namespace ahead of the
        // worker's manifest (the Acta assembly's own generated ActaJobs), so each namespace carries
        // its maintenance catalog (unless JobsOptions.Advanced.RunSystemJobs is off, e.g. external
        // maintenance). System jobs are identified by their reserved sys. names.
        var frameworkNames = SystemJobs.For(options.Advanced.RunSystemJobs, registration.Relay is not null);

        // A deploy registers the system and the manifest's descriptors in ONE batch: one round
        // trip, one set for the shape checks below, and every definition arrives with its complete
        // schedule set, which register_schedules needs because it orphans, on each slot it is
        // given, the schedules that slot's batch omits. Registration touches nothing
        // the batch does not name, so a definition absent from it keeps running.
        ImmutableArray<JobDescriptor> allDescriptors =
        [
            .. ActaJobs.Descriptors.Descriptors.Where(d => frameworkNames.Contains(d.JobName)),
            .. registration.Manifest.Descriptors,
        ];
        ValidateHasDescriptors(ns, allDescriptors);
        ValidateUniqueJobNames(allDescriptors);
        allDescriptors = CatalogScheduleMerger.Merge(ns, allDescriptors, registration.Schedules);
        ValidateScheduleTimeZones(allDescriptors);
        ValidateScheduleBounds(allDescriptors);
        ValidateScheduleDeclarations(allDescriptors);
        ValidateTenantRequirements(allDescriptors);
        ValidateDeadlineRequirements(allDescriptors);
        foreach (var descriptor in allDescriptors)
        {
            JobDefinitionRegistration.ValidateDescriptorShape(descriptor, ns);
        }

        // Environment gating, once, after the checks that cover every declaration: a schedule declared for other
        // environments (it names some, and not this one) is treated from here on exactly as if undeclared, so the
        // definition's hash and the schedule registration see the same set.
        var env = options.EnvironmentName;
        return
        [
            .. allDescriptors.Select(d =>
                d.Schedules.IsDefaultOrEmpty
                    ? d
                    : d with
                    {
                        Schedules = [.. d.Schedules.Where(s => ScheduleEnvironment.IsActiveIn(s.Environments, env))],
                    }
            ),
        ];
    }

    /// <summary>
    /// A manifest-less worker with framework jobs disabled would claim namespace jobs it can never
    /// dispatch; the claimed rows would rot until lease recovery. Enqueue-only deployments don't
    /// call AddWorker() and never reach this registrar.
    /// </summary>
    internal static void ValidateHasDescriptors(string namespaceName, ImmutableArray<JobDescriptor> descriptors)
    {
        if (descriptors.IsEmpty)
        {
            throw new InvalidOperationException(
                $"Worker namespace '{namespaceName}' registers no job descriptors, so it would claim jobs it can never "
                    + "dispatch. Give its manifest a job, enable JobsOptions.Advanced.RunSystemJobs, or add no worker in a "
                    + "process that only enqueues."
            );
        }
    }

    /// <summary>
    /// The generator rejects duplicate job names only within one generated manifest; a worker
    /// combines the framework manifest plus every registered manifest, so the combined set must be
    /// validated before any catalog write. A collision would otherwise register last-writer-wins
    /// and dispatch an arbitrary one of the colliding handlers.
    /// </summary>
    internal static void ValidateUniqueJobNames(ImmutableArray<JobDescriptor> descriptors)
    {
        var duplicates = descriptors
            .GroupBy(d => d.JobName, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"'{g.Key}' ({string.Join(", ", g.Select(d => $"{d.HandlerType.FullName}.{d.MethodName}"))})")
            .ToArray();
        if (duplicates.Length > 0)
        {
            throw new InvalidOperationException(
                "Duplicate job names across combined manifests: "
                    + string.Join("; ", duplicates)
                    + ". Job names must be unique within a worker namespace."
            );
        }
    }

    /// <summary>
    /// Fail fast on an unresolvable schedule timezone before any catalog write. A bad identifier
    /// would otherwise surface deep in the claim and fire path. This applies to every schedule that
    /// reads its zone: a cron, a calendar, and any schedule held to an availability calendar's windows. An
    /// interval on its own ignores zones by design, and its id is held to ASCII only. Operator overrides
    /// applied through SQL templates remain the operator's responsibility.
    /// </summary>
    internal static void ValidateScheduleTimeZones(ImmutableArray<JobDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (descriptor.Schedules.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (var schedule in descriptor.Schedules)
            {
                // The column is ASCII, and a firing's envelope carries the id through SQL as ASCII text.
                if (schedule.TimeZoneId is { } id)
                {
                    if (!Ascii.IsValid(id))
                    {
                        throw new InvalidOperationException(
                            $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares TimeZoneId '{id}', "
                                + "which holds a character outside ASCII. No time zone id does."
                        );
                    }

                    if (!string.IsNullOrWhiteSpace(id) && !TimeZoneSyntax.IsValidIanaOrUtc(id))
                    {
                        throw new InvalidOperationException(
                            $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares TimeZoneId '{id}', "
                                + "which is not a valid IANA time-zone id. Use \"UTC\" or an IANA zone id such as \"Europe/Ljubljana\"."
                        );
                    }
                }

                var readsZone =
                    schedule.ExpressionKind is ScheduleExpressionKind.Cron or ScheduleExpressionKind.Calendar
                    || schedule.AvailabilityCalendarName is not null;
                if (!readsZone || string.IsNullOrWhiteSpace(schedule.TimeZoneId))
                {
                    continue;
                }

                if (!TimeZoneInfo.TryFindSystemTimeZoneById(schedule.TimeZoneId, out _))
                {
                    throw new InvalidOperationException(
                        $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares TimeZoneId "
                            + $"'{schedule.TimeZoneId}', which does not resolve on this host. Use \"UTC\" or an IANA id "
                            + "such as \"Europe/Ljubljana\"."
                    );
                }
            }
        }
    }

    /// <summary>
    /// Fail fast on a schedule the engine could never run: a kind, strategy, full behavior, or expire action that is
    /// no member of its family, which is stored as a code no admission pass lists, or an interval the parser refuses.
    /// The generator writes none of these; this check is for a descriptor built by hand.
    /// </summary>
    internal static void ValidateScheduleDeclarations(ImmutableArray<JobDescriptor> descriptors) =>
        CatalogScheduleMerger.ValidateDeclarations(descriptors);

    /// <summary>
    /// Fail fast on a schedule bound that is not a UTC instant, or a start not earlier than the end. The generator
    /// reports the same rule as ACTA0129 for a generated manifest; this check is for a descriptor built by hand.
    /// </summary>
    internal static void ValidateScheduleBounds(ImmutableArray<JobDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (descriptor.Schedules.IsDefaultOrEmpty)
            {
                continue;
            }

            foreach (var schedule in descriptor.Schedules)
            {
                RequireUtc(descriptor, schedule, nameof(ScheduleDescriptor.StartAtUtc), schedule.StartAtUtc);
                RequireUtc(descriptor, schedule, nameof(ScheduleDescriptor.EndBeforeUtc), schedule.EndBeforeUtc);
                if (schedule.StartAtUtc >= schedule.EndBeforeUtc)
                {
                    throw new InvalidOperationException(
                        $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares StartAtUtc "
                            + $"{schedule.StartAtUtc:O} and EndBeforeUtc {schedule.EndBeforeUtc:O}; occurrences fall in "
                            + "[start, end), so the start is earlier than the end."
                    );
                }
            }
        }

        static void RequireUtc(JobDescriptor descriptor, ScheduleDescriptor schedule, string member, DateTime? bound)
        {
            if (bound is { } value)
            {
                if (value.Kind != DateTimeKind.Utc)
                {
                    throw new InvalidOperationException(
                        $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares {member} of kind "
                            + $"{value.Kind}; a bound is a UTC instant."
                    );
                }

                if (value.Ticks % TimeSpan.TicksPerMillisecond != 0)
                {
                    throw new InvalidOperationException(
                        $"Job '{descriptor.JobName}' schedule '{schedule.ScheduleName}' declares {member} {value:O}, "
                            + "which is finer than a millisecond, the precision schedule bounds are stored at."
                    );
                }
            }
        }
    }

    /// <summary>
    /// Fail fast on a permanent job's definition that declares a deadline: the deadline anchors to job creation and a
    /// permanent job's row lives forever, so a Strict deadline would terminally cancel it the first time it is claimed past
    /// that anchor, and an Advisory one could never mean anything a firing could act on. A per-occurrence root is a new
    /// job at each admission, so its deadline counts from there.
    /// </summary>
    internal static void ValidateDeadlineRequirements(ImmutableArray<JobDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (
                descriptor.DeadlineSeconds is not null
                && !descriptor.Schedules.IsDefaultOrEmpty
                && descriptor.ScheduledDelivery == ScheduledDelivery.Permanent
            )
            {
                throw new InvalidOperationException(
                    $"Job '{descriptor.JobName}' declares Deadline together with a schedule and permanent delivery. "
                        + "A deadline anchors to job creation, and a permanent job is created once and lives forever, so "
                        + "the combination would cancel the job instead of bounding a firing. Declare "
                        + "ScheduledDelivery = ScheduledDelivery.PerOccurrence for a deadline per occurrence."
                );
            }
        }
    }

    /// <summary>
    /// Refuses a definition whose declared delivery differs from the stored one, before any catalog write: a permanent
    /// slot and per-occurrence roots are different rows with different owners, so a mode never changes in place.
    /// </summary>
    internal static void ValidateScheduledDelivery(
        string namespaceName,
        ImmutableArray<JobDescriptor> descriptors,
        IReadOnlyCollection<StoredDefinitionContract> stored
    )
    {
        var storedByName = stored.ToDictionary(s => s.DefinitionName, s => s.Effective.ScheduledDelivery, StringComparer.Ordinal);
        foreach (var descriptor in descriptors)
        {
            if (storedByName.TryGetValue(descriptor.JobName, out var registered) && registered != descriptor.ScheduledDelivery)
            {
                throw new InvalidOperationException(
                    $"Job '{descriptor.JobName}' declares ScheduledDelivery = {descriptor.ScheduledDelivery}, but namespace "
                        + $"'{namespaceName}' registered it as {registered}. A definition's delivery is immutable once registered: "
                        + $"register the {descriptor.ScheduledDelivery} mode under a new job name."
                );
            }
        }
    }

    /// <summary>
    /// Refuses the deploy before any catalog write when a schedule it registers names a calendar that is not
    /// ready, listing every such schedule with what its calendar lacks: no published version, a version of the other
    /// role, or a version this build cannot read. A calendar is published by a deploy step before the workers that name
    /// it start; a worker never publishes one. Answers the resolver over that read, which the schedule plan uses.
    /// </summary>
    private async Task<Func<ScheduleTiming, ScheduleSource>> ValidateCalendarsAsync(
        string ns,
        int namespaceId,
        ImmutableArray<JobDescriptor> descriptors,
        DbTransaction transaction,
        CancellationToken ct
    )
    {
        // A retired definition a build declares again is judged with the rest: registration makes it Active and the plan
        // resolves its schedules.
        var schedules = descriptors
            .Where(d => !d.Schedules.IsDefaultOrEmpty)
            .SelectMany(d =>
                d.Schedules.Select(s =>
                    (
                        Path: $"{ns}/{d.JobName}/{s.ScheduleName}",
                        Timing: new ScheduleTiming(s.Expression, s.ExpressionKind, null, null, s.AvailabilityCalendarName)
                    )
                )
            )
            .ToList();
        var resolve = await calendars.PreloadAsync(namespaceId, schedules.SelectMany(s => s.Timing.CalendarNames()), transaction, ct);

        var problems = schedules
            .SelectMany(s => resolve(s.Timing).Problems().Select(problem => $"Schedule '{s.Path}': {problem}"))
            .ToList();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"Namespace '{ns}' cannot be deployed: a schedule names a calendar that is not ready. Publish each calendar "
                    + "before the deploy of the jobs that name it; nothing was written."
                    + Environment.NewLine
                    + string.Join(Environment.NewLine, problems)
            );
        }

        return resolve;
    }

    /// <summary>
    /// Fail fast on a tenant-required recurring definition: schedule slots are enqueued tenant-less by the runtime, so
    /// every slot fire would trip the enqueue guard instead of surfacing at the deploy.
    /// </summary>
    private static void ValidateTenantRequirements(ImmutableArray<JobDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (descriptor.TenantRequirement == TenantRequirement.Required && !descriptor.Schedules.IsDefaultOrEmpty)
            {
                throw new InvalidOperationException(
                    $"Job '{descriptor.JobName}' declares TenantRequirement = Required together with a schedule. "
                        + "A declared schedule runs without a tenant, so a scheduled definition cannot require one."
                );
            }
        }
    }

    /// <summary>
    /// Definition-sourced recurring slots: reconcile each scheduled definition's slot + schedules against persisted
    /// cursors at a deploy. The upsert set is the union of {descriptors that declare >= 1 [Schedule]} and {definitions
    /// with persisted schedule state}, so removed schedules can pause an existing slot, while ordinary non-scheduled jobs
    /// are never touched. A retired definition the build no longer declares keeps its schedules as the retire left them.
    /// Answers the declared recurring jobs whose slot an operator's pause holds.
    /// </summary>
    private async Task<(List<string> Paused, bool Changed)> ReconcileSchedulesAsync(
        string namespaceName,
        int namespaceId,
        Dictionary<int, JobDescriptor> descriptorById,
        DateTime nowUtc,
        Func<ScheduleTiming, ScheduleSource> resolve,
        DbTransaction transaction,
        CancellationToken ct
    )
    {
        var stored = (await _schedules.ListScheduleStatesAsync(namespaceId, transaction, ct)).States;

        // definition id -> (schedule name -> stored cursor + operator lifecycle), split by origin so code deploys
        // never mutate or orphan dynamic schedules, fail fast on collisions, and still revive retired dynamic ones.
        var storedDeclaredByDefinition = new Dictionary<int, Dictionary<string, StoredScheduleState>>();
        var storedDynamicByDefinition = new Dictionary<int, Dictionary<string, StoredScheduleState>>();
        foreach (var s in stored)
        {
            if (s.Origin == ScheduleOrigin.Dynamic)
            {
                if (!storedDynamicByDefinition.TryGetValue(s.DefinitionId, out var dynamicByName))
                {
                    dynamicByName = new Dictionary<string, StoredScheduleState>(StringComparer.Ordinal);
                    storedDynamicByDefinition[s.DefinitionId] = dynamicByName;
                }
                dynamicByName[s.ScheduleName] = s;
                continue;
            }

            if (!storedDeclaredByDefinition.TryGetValue(s.DefinitionId, out var byName))
            {
                byName = new Dictionary<string, StoredScheduleState>(StringComparer.Ordinal);
                storedDeclaredByDefinition[s.DefinitionId] = byName;
            }
            byName[s.ScheduleName] = s;
        }

        // Fail before any schedule write if a deploy declares a schedule whose name is already owned by a dynamic row.
        foreach (var (defId, descriptor) in descriptorById)
        {
            if (descriptor.Schedules.IsDefaultOrEmpty || !storedDynamicByDefinition.TryGetValue(defId, out var dynamicByName))
            {
                continue;
            }
            foreach (var schedule in descriptor.Schedules)
            {
                if (dynamicByName.ContainsKey(schedule.ScheduleName))
                {
                    throw new InvalidOperationException(
                        $"Schedule '{schedule.ScheduleName}' of job '{descriptor.JobName}' in namespace '{namespaceName}' "
                            + "already exists as a dynamic schedule. Remove the dynamic schedule before declaring one "
                            + "with the same name in code."
                    );
                }
            }
        }

        // Preload any calendars referenced by dynamic schedules being revived from a retired definition.
        var retiredDynamicTimings = storedDynamicByDefinition
            .Where(kv => descriptorById.ContainsKey(kv.Key))
            .SelectMany(kv => kv.Value.Values)
            .Where(s => string.Equals(s.TimingFingerprint, "retired", StringComparison.Ordinal) && s.Expression is not null)
            .Select(s => (State: s, Timing: DynamicTimingOf(s)))
            .ToList();
        var dynamicCalendars = retiredDynamicTimings.SelectMany(x => x.Timing.CalendarNames()).Distinct(StringComparer.Ordinal).ToList();
        var resolveDynamic =
            dynamicCalendars.Count > 0 ? await calendars.PreloadAsync(namespaceId, dynamicCalendars, transaction, ct) : resolve;

        // Include definitions with declared schedules, stored declared rows, or stored dynamic schedules so deploys
        // refresh Permanent slots (default input, recording, priority) and revive dynamic schedules of revived defs.
        var inScope = new HashSet<int>();
        foreach (var (defId, descriptor) in descriptorById)
        {
            if (!descriptor.Schedules.IsDefaultOrEmpty)
            {
                inScope.Add(defId);
            }
        }
        foreach (var defId in storedDeclaredByDefinition.Keys)
        {
            inScope.Add(defId);
        }
        foreach (var defId in storedDynamicByDefinition.Keys)
        {
            inScope.Add(defId);
        }

        // The calendars the plan resolves were read and checked before the first catalog write (ValidateCalendarsAsync).
        // Nothing about the resolution is stored: the admitter resolves each name afresh at every evaluation.
        var definitions = new List<DefinitionSchedules>(inScope.Count);
        var paused = new List<string>();
        var schedulesChanged = false;

        foreach (var defId in inScope.Order())
        {
            if (!descriptorById.TryGetValue(defId, out var descriptor))
            {
                // Persisted schedules for a definition no longer in this manifest, retired or not: leave its slot alone
                // (definition retirement is a separate concern, not schedule reconciliation).
                continue;
            }

            List<ScheduleDescriptor> declared = descriptor.Schedules.IsDefaultOrEmpty ? [] : [.. descriptor.Schedules];
            var storedForDef = storedDeclaredByDefinition.TryGetValue(defId, out var byName)
                ? byName
                : (IReadOnlyDictionary<string, StoredScheduleState>)new Dictionary<string, StoredScheduleState>();

            var planned = ScheduleRegistrationPlan.Plan(declared, storedForDef, nowUtc, resolve);
            var slotSchedules = new List<SlotSchedule>(planned);
            schedulesChanged |=
                planned.Count != storedForDef.Count
                || planned.Any(s => !storedForDef.TryGetValue(s.ScheduleName, out var e) || e.TimingFingerprint != s.TimingFingerprint);

            // Revive dynamic schedules that were unfingerprinted ('retired') when their definition was retired.
            if (storedDynamicByDefinition.TryGetValue(defId, out var dynamicForDef))
            {
                foreach (var dyn in dynamicForDef.Values)
                {
                    if (!string.Equals(dyn.TimingFingerprint, "retired", StringComparison.Ordinal) || dyn.Expression is null)
                    {
                        continue;
                    }
                    schedulesChanged = true;
                    var timing = DynamicTimingOf(dyn);
                    DateTime? next = null;
                    try
                    {
                        next = NextOccurrenceCalculator.Next(resolveDynamic(timing).Bound(), nowUtc);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or CalendarUnavailableException)
                    {
                        // An archived or invalid calendar leaves the revived dynamic schedule exhausted cleanly.
                    }
                    slotSchedules.Add(
                        new SlotSchedule(
                            dyn.ScheduleName,
                            timing.Expression,
                            timing.TimeZoneId,
                            MisfireStrategy.Skip,
                            timing.ExpressionKind,
                            null,
                            next,
                            timing.IntervalAnchorAtUtc,
                            AvailabilityCalendarName: timing.AvailabilityCalendarName,
                            StartAtUtc: timing.StartAtUtc,
                            EndBeforeUtc: timing.EndBeforeUtc
                        )
                    );
                }
            }

            // Registration leaves a held slot as it stands; every deploy that commits says so.
            var slot = storedForDef.Values.FirstOrDefault()
                ?? (storedDynamicByDefinition.TryGetValue(defId, out var dynMap) ? dynMap.Values.FirstOrDefault() : null);
            if ((declared.Count > 0 || storedDynamicByDefinition.ContainsKey(defId)) && slot?.SlotStatus == JobStatus.Paused)
            {
                paused.Add(descriptor.JobName);
            }

            var (inputFormatId, inputBytes) = JobDefinitionRegistration.DefaultInputOf(descriptor, serializers);

            definitions.Add(
                new DefinitionSchedules(
                    NamespaceId: namespaceId,
                    DefinitionId: defId,
                    InputFormatId: inputFormatId,
                    Input: inputBytes,
                    ScheduledDelivery: descriptor.ScheduledDelivery,
                    Schedules: slotSchedules
                )
            );
        }

        // No declared job has a schedule here or a stored one: every statement of the registration is keyed on the
        // definitions it is given, so with none it would write nothing.
        if (definitions.Count == 0)
        {
            return (paused, schedulesChanged);
        }

        // A C#-allocated public ref per slot, consumed only when the slot job row is freshly
        // inserted; an existing slot keeps its stored ref (the upsert never overwrites job_ref).
        var slotRefs = new Guid[definitions.Count];
        for (var i = 0; i < slotRefs.Length; i++)
        {
            slotRefs[i] = JobRef.New().Value;
        }

        await _schedules.RegisterSchedulesAsync(new RegisterSchedulesCommand(namespaceId, definitions, slotRefs, transaction), ct);
        return (paused, schedulesChanged);
    }

    private static ScheduleTiming DynamicTimingOf(StoredScheduleState s) =>
        new(
            s.Expression!,
            s.ExpressionKind ?? ScheduleExpressionKind.Cron,
            s.TimeZoneId,
            s.IntervalAnchorAtUtc is { } a ? DateTime.SpecifyKind(a, DateTimeKind.Utc) : null,
            s.AvailabilityCalendarName,
            s.StartAtUtc is { } st ? DateTime.SpecifyKind(st, DateTimeKind.Utc) : null,
            s.EndBeforeUtc is { } eb ? DateTime.SpecifyKind(eb, DateTimeKind.Utc) : null
        );
}

/// <summary>
/// Which jobs of the generated <c>ActaJobs</c> framework manifest a worker namespace registers, whether its worker
/// runs crash recovery, and the retry curve those jobs share. <see cref="JobsAdvancedOptions.RunSystemJobs"/> brings the maintenance set; an outbox relay brings
/// <c>sys.outbox</c>, which is opt-in and registers only through <c>AddOutboxRelay</c>. Either one needs crash recovery
/// and <c>sys.alerts</c>, so a relay brings them even when automatic registration is off, and never forces the
/// unrelated <c>sys.retention</c>.
/// </summary>
internal static class SystemJobs
{
    /// <summary>
    /// The retry curve every <c>sys.*</c> job declares: a failed tick comes back within a minute, where a job's default
    /// curve reaches a day.
    /// </summary>
    public const string Backoff = "15s..1m x2 ~10%";

    public static IReadOnlySet<string> For(bool runSystemJobs, bool hasRelay)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (runSystemJobs || hasRelay)
        {
            names.Add("sys.alerts");
        }

        if (runSystemJobs)
        {
            names.Add("sys.retention");
        }

        if (hasRelay)
        {
            names.Add("sys.outbox");
        }

        return names;
    }

    /// <summary>Whether the worker's heartbeat takes crash recovery passes, under the same rule as <c>sys.alerts</c>.</summary>
    public static bool RunsRecovery(bool runSystemJobs, bool hasRelay) => runSystemJobs || hasRelay;
}

/// <summary>
/// Environment gating for declared schedules. A <c>[Schedule]</c> whose <c>Environments</c> is empty
/// is a wildcard active in every environment; otherwise it registers only when the worker's current
/// environment (<see cref="JobsOptions.EnvironmentName"/>) matches one of its declared names,
/// case-insensitively, mirroring .NET host-environment comparison. A scoped schedule is inactive when
/// the current environment is unknown (null or empty), so an environment-scoped schedule never fires on
/// a host that has not declared which environment it is.
/// </summary>
internal static class ScheduleEnvironment
{
    public static bool IsActiveIn(ImmutableArray<string> environments, string? currentEnvironment) =>
        environments.IsDefaultOrEmpty || environments.Contains(currentEnvironment ?? string.Empty, StringComparer.OrdinalIgnoreCase);
}
