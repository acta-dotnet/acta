using Microsoft.CodeAnalysis;
using static Acta.Generators.ActaManifestGenerator;

namespace Acta.Generators;

internal static partial class ManifestDiagnostics
{
    /// <summary>
    /// ACTA0101: duplicate [Job] name within the manifest.
    /// </summary>
    public static DiagnosticRecord DuplicateJobName(DiscoveredJob job) =>
        new(
            DuplicateName,
            $"Duplicate `[Job(\"{job.JobName}\")]` name on `{job.HandlerTypeReadable}.{job.MethodName}`. Job names are unique within the manifest.",
            job.Location
        );

    /// <summary>
    /// ACTA0102: invalid [Job] name.
    /// </summary>
    public static DiagnosticRecord InvalidJobName(DiscoveredJob job) =>
        new(
            InvalidName,
            $"`[Job(\"{job.JobName}\")]` is not a valid JobName. Names are dotted kebab-case (`[a-z][a-z0-9-]*` segments joined by `.`, no trailing dash), at most 128 chars; the `sys.` prefix is reserved for system jobs.",
            job.Location
        );

    /// <summary>
    /// ACTA0153: a [JobNamespace] name, on the assembly or on a class, that no worker could run in.
    /// </summary>
    public static DiagnosticRecord InvalidJobNamespace(DeclaredNamespace declared, bool onAssembly) =>
        new(
            InvalidNamespace,
            $"`[{(onAssembly ? "assembly: " : "")}JobNamespace(\"{declared.Name}\")]` is not a valid namespace name. Names are dotted kebab-case (`[a-z][a-z0-9-]*` segments joined by `.`, no trailing dash), at most 64 chars; `sys` and the `sys.` prefix are reserved for the system namespace.",
            declared.Location.ToLocation()
        );

    /// <summary>
    /// ACTA0154: a project with jobs and no [JobNamespace] on its assembly or on a class of a job, reported at one of its jobs.
    /// </summary>
    public static DiagnosticRecord UndeclaredJobNamespace(DiscoveredJob job) =>
        new(
            UndeclaredNamespace,
            "This project has jobs and declares no namespace. Add [assembly: JobNamespace(\"...\")] with the name its jobs are stored under. The name also names the class generated for the worker: \"shipping\" gives ShippingJobs, for AddWorker<ShippingJobs>().",
            job.Location
        );

    /// <summary>
    /// ACTA0159: a type the project declares in its root namespace under the name of the manifest generated there.
    /// </summary>
    public static DiagnosticRecord ManifestNameTaken(OwnType own, string jobNamespace) =>
        new(
            ManifestNameInUse,
            $"`{own.Name}` is the name of the class Acta generates for the namespace \"{jobNamespace}\", the one `AddWorker<{own.Name}>()` takes. Rename this type{(own.Name.EndsWith("Jobs", System.StringComparison.Ordinal) ? $", for example to `{own.Name.Substring(0, own.Name.Length - 4)}Handlers`" : "")}.",
            own.Location.ToLocation()
        );

    /// <summary>
    /// ACTA0103: invalid handler signature; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord AsyncVoid(IMethodSymbol method, Location location) =>
        new(
            InvalidSignature,
            $"`[Job]` method `{method.Name}` is `async void`. Async handlers must return `Task`, `Task<TResult>`, `ValueTask`, or `ValueTask<TResult>` so the framework can await completion.",
            location
        );

    public static DiagnosticRecord DuplicateFrameworkParameter(IMethodSymbol method, IParameterSymbol p, Location location) =>
        new(
            InvalidSignature,
            $"`[Job]` method `{method.Name}` declares a second `{p.Type.Name}` parameter, `{p.Name}`. A handler takes at most one `JobContext` and one `CancellationToken`; canonical shape is `Handle(TIn, JobContext, CancellationToken)`.",
            location
        );

    public static DiagnosticRecord OpenGenericHandler(IMethodSymbol method, Location location) =>
        new(
            InvalidSignature,
            $"`[Job]` method `{method.Name}` is generic. Open-generic handler methods are invalid; every descriptor must resolve to a closed concrete TIn (and optional TResult). Replace the type parameters with concrete types.",
            location
        );

    public static DiagnosticRecord InaccessibleHandler(IMethodSymbol method, Location location) =>
        new(
            InvalidSignature,
            $"`[Job]` method `{method.Name}` is {Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetText(method.DeclaredAccessibility)}. The source-generated manifest calls it from a class of its own, so a job handler is `public`, `internal`, or `protected internal`.",
            location
        );

    public static DiagnosticRecord InaccessibleContainingType(IMethodSymbol method, INamedTypeSymbol container, Location location) =>
        new(
            InvalidSignature,
            $"`[Job]` method `{method.Name}`'s containing type `{container.Name}` is {Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetText(container.DeclaredAccessibility)}. The source-generated manifest names the type, so a job handler lives on a `public`, `internal`, or `protected internal` type.",
            location
        );

    public static DiagnosticRecord GenericContainingType(IMethodSymbol method, INamedTypeSymbol container, Location location) =>
        new(
            InvalidSignature,
            $"`[Job]` method `{method.Name}` is declared in the generic type `{container.Name}`. The manifest names one closed handler type per job; declare the handler in a type with no type parameters.",
            location
        );

    public static DiagnosticRecord ValueTypeHandler(IMethodSymbol method, Location location) =>
        new(
            InvalidSignature,
            $"`[Job]` method `{method.Name}` is an instance method of the struct `{method.ContainingType.Name}`. A handler instance is resolved from DI or constructed for the attempt, which takes a class; make the method `static` or the type a class.",
            location
        );

    /// <summary>
    /// ACTA0104: duplicate input type within the manifest (warning; the manifest still emits).
    /// </summary>
    public static DiagnosticRecord DuplicateInputType(DiscoveredJob job, string inputTypeName) =>
        new(
            DuplicateInput,
            $"Input type `{inputTypeName}` is declared by multiple `[Job]` handlers in this manifest; typed enqueue cannot resolve a unique route from it. Give the jobs distinct input types, or enqueue them through the generated call, which names the job: `{ManifestSourceWriter.PascalCase(job.JobName)}(...)` on the manifest.",
            job.Location
        );

    /// <summary>
    /// ACTA0106: contract member name collision within the manifest (warning; the jobs stay
    /// valid, only their contract members are omitted).
    /// </summary>
    public static DiagnosticRecord ContractMemberCollision(DiscoveredJob job, string memberName) =>
        new(
            ContractCollision,
            $"`[Job(\"{job.JobName}\")]` produces generated member `{memberName}`, which collides with another job's in this manifest, or with `Descriptors`, the manifest type name, or an `object` member, once separators are removed and case is ignored (e.g. `send-mail` and `sendmail`, or `descriptors`). Rename the job for a call factory; the colliding members are omitted (`Descriptors` and the typed/raw enqueue paths are unaffected).",
            job.Location
        );

    /// <summary>
    /// ACTA0105: invalid [Job] policy value; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord InvalidPolicyValue(string argument, string value, string requirement, Location location) =>
        new(
            InvalidPolicy,
            $"`[Job]` argument `{argument}` value `{value}` is invalid. {requirement} The framework default is used until corrected.",
            location
        );

    /// <summary>ACTA0105: a [Job]'s Backoff that is neither one delay nor a curve.</summary>
    public static DiagnosticRecord InvalidBackoff(string value, Location location) =>
        new(
            InvalidPolicy,
            $"`[Job]` argument `Backoff` value `\"{value}\"` is not a backoff. Write one delay (`\"30s\"`) or a curve of first delay, longest delay, factor and jitter (`\"1m..8h x2 ~10%\"`). The framework default is used until corrected.",
            location
        );

    /// <summary>
    /// ACTA0121: invalid [Schedule] declaration; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord ScheduleWithoutJob(IMethodSymbol method, Location location) =>
        new(
            InvalidSchedule,
            $"Method `{method.Name}` declares `[Schedule]` without `[Job]`. A schedule rides a job definition; add `[Job(\"...\")]` to the method.",
            location
        );

    public static DiagnosticRecord InvalidScheduleName(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidSchedule,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` is not a valid schedule name. Names use `[a-z0-9][a-z0-9_-]*` segments without trailing `-` or `_` joined by `.`, at most 128 chars; the `sys.` prefix is reserved for system schedules.",
            job.Location
        );

    public static DiagnosticRecord DuplicateScheduleName(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidSchedule,
            $"`[Job(\"{job.JobName}\")]` declares `[Schedule(\"{scheduleName}\")]` more than once. Schedule names are unique within the definition.",
            job.Location
        );

    public static DiagnosticRecord BlankScheduleExpression(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidSchedule,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` has a blank expression. Supply a cron expression (Cronos dialect) or an interval duration (e.g. `\"5m\"` or `\"PT5M\"`).",
            job.Location
        );

    public static DiagnosticRecord LanedSchedule(DiscoveredJob job) =>
        new(
            InvalidSchedule,
            $"`[Job(\"{job.JobName}\")]` declares a `Lane` and a `[Schedule]`. Scheduled definitions cannot declare a lane; drop the lane (schedule concurrency is bounded by `MaxOutstanding` and `FullBehavior`), or enqueue laned work from the scheduled job.",
            job.Location
        );

    public static DiagnosticRecord BlankScheduleEnvironment(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidSchedule,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` lists a blank `Environments` entry. Every entry is a non-empty environment name.",
            job.Location
        );

    /// <summary>
    /// ACTA0122: invalid schedule expression.
    /// </summary>
    public static DiagnosticRecord InvalidScheduleExpression(DiscoveredJob job, string scheduleName, string expression) =>
        new(
            InvalidScheduleExpr,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` expression `\"{expression}\"` is not a valid cron expression (Cronos dialect, 5 or 6 fields) or an interval of whole milliseconds, at least one second, and no years or months (e.g. `\"5m\"`, `\"PT5M\"`, or `\"P1D\"`).",
            job.Location
        );

    /// <summary>
    /// ACTA0123: scheduled handler whose input cannot be default-constructed.
    /// </summary>
    public static DiagnosticRecord ScheduledInputNotConstructible(IMethodSymbol method, ITypeSymbol inputType, Location location) =>
        new(
            ScheduledInputCtor,
            $"`[Job]` method `{method.Name}` declares one or more `[Schedule]` but its input `{inputType.ToDisplayString()}` has no accessible parameterless constructor. A scheduled job, permanent or per-occurrence, seeds its payload from `new {inputType.Name}()`; give the input a parameterless constructor or use a parameterless record (e.g. `record Reconcile;`).",
            location
        );

    public static DiagnosticRecord ScheduledArguments(IMethodSymbol method, Location location) =>
        new(
            ScheduledInputCtor,
            $"`[Job]` method `{method.Name}` declares one or more `[Schedule]` but takes several input parameters. A scheduled job, permanent or per-occurrence, seeds its payload from a parameterless constructor, which the generated argument record has none of; take one input record with a parameterless constructor.",
            location
        );

    /// <summary>
    /// ACTA0124: invalid [Schedule] policy value; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord InvalidScheduleMaxOutstanding(DiscoveredJob job, string scheduleName, int maxOutstanding) =>
        new(
            InvalidSchedulePolicy,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `MaxOutstanding = {maxOutstanding}`. A schedule allows at least one unsettled occurrence.",
            job.Location
        );

    public static DiagnosticRecord InvalidScheduleFullBehavior(DiscoveredJob job, string scheduleName, byte fullBehaviorId) =>
        new(
            InvalidSchedulePolicy,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `FullBehavior` to `{fullBehaviorId}`. The behavior is `ScheduleFullBehavior.Wait` or `ScheduleFullBehavior.Skip`.",
            job.Location
        );

    public static DiagnosticRecord InvalidScheduleMisfireStrategy(DiscoveredJob job, string scheduleName, byte misfireStrategyId) =>
        new(
            InvalidSchedulePolicy,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `MisfireStrategy` to `{misfireStrategyId}`. The strategy is `MisfireStrategy.Skip`, `CatchUpOnce`, `CatchUpLatest`, or `CatchUpAll`.",
            job.Location
        );

    public static DiagnosticRecord InvalidScheduleTimeZone(DiscoveredJob job, string scheduleName, string timeZoneId) =>
        new(
            InvalidSchedulePolicy,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `TimeZoneId = \"{timeZoneId}\"`, which is not a valid IANA time-zone id. Use \"UTC\" or an IANA zone id such as \"Europe/Ljubljana\".",
            job.Location
        );

    /// <summary>
    /// ACTA0125: a Permanent definition's schedule asking for more than its one slot.
    /// </summary>
    public static DiagnosticRecord PermanentScheduleCapacity(DiscoveredJob job, string scheduleName, int maxOutstanding) =>
        new(
            PermanentCapacity,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `MaxOutstanding = {maxOutstanding}`, but the definition delivers through one permanent job, which holds one occurrence at a time. Drop `MaxOutstanding`, or declare `ScheduledDelivery = ScheduledDelivery.PerOccurrence` under a new job name.",
            job.Location
        );

    /// <summary>
    /// ACTA0126: a [Schedule] expiration missing its other half or out of range; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord ScheduleExpireAfterWithoutAction(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidScheduleExpiration,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `ExpireAfter` but no `ExpireAction`. Say what the schedule does after an expired occurrence: `ScheduleExpireAction.Continue` or `ScheduleExpireAction.Pause`.",
            job.Location
        );

    public static DiagnosticRecord ScheduleExpireActionWithoutAfter(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidScheduleExpiration,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `ExpireAction` but no `ExpireAfter`. Give the age an occurrence expires at, e.g. `ExpireAfter = \"1h\"`, or drop `ExpireAction`.",
            job.Location
        );

    public static DiagnosticRecord ScheduleExpireAfterNotPositive(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidScheduleExpiration,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `ExpireAfter` to zero. An occurrence expires at an age of at least one second.",
            job.Location
        );

    public static DiagnosticRecord InvalidScheduleExpireAction(DiscoveredJob job, string scheduleName, byte expireActionId) =>
        new(
            InvalidScheduleExpiration,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `ExpireAction` to `{expireActionId}`. The action is `ScheduleExpireAction.Continue` or `ScheduleExpireAction.Pause`.",
            job.Location
        );

    /// <summary>
    /// ACTA0127: a [Schedule] whose occurrence source or calendar binding is incomplete; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord ScheduleExpressionWithCalendar(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidScheduleSource,
            $"`[Schedule(\"{scheduleName}\", ...)]` on `[Job(\"{job.JobName}\")]` gives an expression and sets `Calendar`. A schedule's occurrences come from one source: keep the expression, or declare `[Schedule(\"{scheduleName}\", Calendar = \"...\")]`.",
            job.Location
        );

    public static DiagnosticRecord ScheduleWithoutSource(DiscoveredJob job, string scheduleName) =>
        new(
            InvalidScheduleSource,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` gives no expression and no `Calendar`. Give a cron or interval expression, or set `Calendar` to a calendar's name.",
            job.Location
        );

    public static DiagnosticRecord BlankScheduleCalendar(DiscoveredJob job, string scheduleName, string property) =>
        new(
            InvalidScheduleSource,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets a blank `{property}`. Name the calendar, e.g. `{property} = \"business-days\"`, or drop `{property}`.",
            job.Location
        );

    public static DiagnosticRecord InvalidScheduleCalendarName(
        DiscoveredJob job,
        string scheduleName,
        string property,
        string calendarName
    ) =>
        new(
            InvalidScheduleSource,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `{property} = \"{calendarName}\"`, which is not a valid calendar name. Names are dotted kebab-case (`[a-z][a-z0-9-]*` segments joined by `.`), at most 128 chars; the `sys.` prefix is reserved for system calendars.",
            job.Location
        );

    /// <summary>
    /// ACTA0129: a [Schedule] bound that is not a UTC instant, or a start not earlier than the end; one ID, per-variant
    /// messages.
    /// </summary>
    public static DiagnosticRecord ScheduleBoundNotInstant(DiscoveredJob job, string scheduleName, string property, string text) =>
        new(
            InvalidScheduleBounds,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `{property} = \"{text}\"`, which is not a UTC instant. Write it as yyyy-MM-ddTHH:mm:ssZ, e.g. `{property} = \"2027-01-01T00:00:00Z\"`.",
            job.Location
        );

    public static DiagnosticRecord ScheduleBoundsInverted(DiscoveredJob job, string scheduleName, string startText, string endText) =>
        new(
            InvalidScheduleBounds,
            $"`[Schedule(\"{scheduleName}\")]` on `[Job(\"{job.JobName}\")]` sets `StartAtUtc = \"{startText}\"` and `EndBeforeUtc = \"{endText}\"`, but the start is not earlier than the end. The schedule's occurrences fall in [start, end), so the start comes first.",
            job.Location
        );

    /// <summary>
    /// ACTA0131: invalid [JobPayloadFormatDeclaration]; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord PayloadFormatIdReserved(CustomPayloadFormat format) =>
        new(
            InvalidPayloadFormat,
            $"`[JobPayloadFormatDeclaration({format.Id}, \"{format.Name}\")]` uses a reserved format id. Custom formats use ids 128..255; 0..127 belong to Acta.",
            format.Location
        );

    public static DiagnosticRecord InvalidPayloadFormatName(CustomPayloadFormat format) =>
        new(
            InvalidPayloadFormat,
            $"`[JobPayloadFormatDeclaration({format.Id}, \"{format.Name}\")]` is not a valid format name. Names are dotted kebab-case (`[a-z][a-z0-9-]*` segments joined by `.`), at most 64 chars, and must not collide with the built-in `json`/`bytes`/`none`.",
            format.Location
        );

    public static DiagnosticRecord DuplicatePayloadFormat(CustomPayloadFormat format, string what) =>
        new(
            InvalidPayloadFormat,
            $"`[JobPayloadFormatDeclaration({format.Id}, \"{format.Name}\")]` duplicates the {what} of another declaration in this compilation. Format ids and names are unique.",
            format.Location
        );

    public static DiagnosticRecord PayloadFormatNotSerializer(CustomPayloadFormat format) =>
        new(
            InvalidPayloadFormat,
            $"`[JobPayloadFormatDeclaration({format.Id}, \"{format.Name}\")]` decorates a class that does not implement `IJobPayloadSerializer`. The attributed class is the serializer for the format.",
            format.Location
        );

    /// <summary>
    /// ACTA0132: invalid [Job] payload-format usage; one ID, per-variant messages.
    /// </summary>
    public static DiagnosticRecord PayloadFormatConflict(string other, Location location) =>
        new(
            InvalidPayloadFormatUsage,
            $"`[Job]` sets both `Format` and `{other}`. `Format` applies to input and result together; use `Format` alone, or the per-side `InputFormat`/`ResultFormat`, not both.",
            location
        );

    public static DiagnosticRecord ResultFormatOnVoidHandler(IMethodSymbol method, Location location) =>
        new(
            InvalidPayloadFormatUsage,
            $"`[Job]` method `{method.Name}` sets `ResultFormat` but returns no result. A void- or `Task`-returning handler has no result payload; remove `ResultFormat`.",
            location
        );

    public static DiagnosticRecord ArgumentsFormat(IMethodSymbol method, string format, Location location) =>
        new(
            InvalidPayloadFormatUsage,
            $"`[Job]` method `{method.Name}` takes several input parameters, which travel as one generated record, and format `\"{format}\"` cannot carry a record. Leave the input format unset for JSON, or name a custom format.",
            location
        );

    public static DiagnosticRecord UnknownPayloadFormat(DiscoveredJob job, string name) =>
        new(
            InvalidPayloadFormatUsage,
            $"`[Job(\"{job.JobName}\")]` references payload format `\"{name}\"`, which is neither a built-in (`json`/`bytes`/`none`) nor a `[JobPayloadFormatDeclaration]` in this compilation. Declare a serializer for it or use a known format name.",
            job.Location
        );
}
