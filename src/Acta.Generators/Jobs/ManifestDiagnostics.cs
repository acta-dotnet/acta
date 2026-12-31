using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;

namespace Acta.Generators;

/// <summary>
/// Every <c>ACTA01xx</c> diagnostic the generator and its analyzers report: the descriptors here, one id per fix
/// category, and the messages of the generator's own beside them.
/// </summary>
internal static partial class ManifestDiagnostics
{
    /// <summary>
    /// Prefix of every ACTA01xx help link: docs/diagnostics.md at the commit this generator was built
    /// from, which SourceLink records as the build metadata of the informational version, or on main
    /// for a build without one. The anchor is the id in lowercase.
    /// </summary>
    internal static readonly string HelpBase = HelpBaseFor(
        typeof(ManifestDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
    );

    internal static string HelpBaseFor(string? informationalVersion)
    {
        var plus = informationalVersion?.IndexOf('+') ?? -1;
        var revision = plus < 0 ? "" : informationalVersion!.Substring(plus + 1);
        var pinned = revision.Length == 40 && revision.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        return $"https://github.com/acta-dotnet/acta/blob/{(pinned ? revision : "main")}/docs/diagnostics.md#";
    }

    /// <summary>
    /// ACTA01xx descriptors. Messages are fully formatted at the check site; every descriptor passes
    /// them through. Static descriptors keep the IDs discoverable for analyzer release tracking (RS2002).
    /// </summary>
    internal static readonly DiagnosticDescriptor DuplicateName = new(
        id: "ACTA0101",
        title: "Job names must be unique within the manifest",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0101"
    );

    internal static readonly DiagnosticDescriptor InvalidName = new(
        id: "ACTA0102",
        title: "Job names must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0102"
    );

    internal static readonly DiagnosticDescriptor InvalidSignature = new(
        id: "ACTA0103",
        title: "Job handler signatures must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0103"
    );

    internal static readonly DiagnosticDescriptor DuplicateInput = new(
        id: "ACTA0104",
        title: "Job input types should route uniquely for typed enqueue",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0104"
    );

    internal static readonly DiagnosticDescriptor InvalidPolicy = new(
        id: "ACTA0105",
        title: "Job policy values must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0105"
    );

    internal static readonly DiagnosticDescriptor ContractCollision = new(
        id: "ACTA0106",
        title: "Job contract member names should not collide",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0106"
    );

    internal static readonly DiagnosticDescriptor FrequentSchedule = new(
        id: "ACTA0108",
        title: "A job on a schedule faster than once a minute should state what it keeps",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0108"
    );

    internal static readonly DiagnosticDescriptor InvalidSchedule = new(
        id: "ACTA0121",
        title: "Job schedule declarations must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0121"
    );

    internal static readonly DiagnosticDescriptor InvalidScheduleExpr = new(
        id: "ACTA0122",
        title: "Job schedule expressions must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0122"
    );

    internal static readonly DiagnosticDescriptor ScheduledInputCtor = new(
        id: "ACTA0123",
        title: "Scheduled job inputs must be constructible",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0123"
    );

    internal static readonly DiagnosticDescriptor InvalidSchedulePolicy = new(
        id: "ACTA0124",
        title: "Job schedule policy values must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0124"
    );

    internal static readonly DiagnosticDescriptor PermanentCapacity = new(
        id: "ACTA0125",
        title: "A permanent job's schedules allow one outstanding occurrence",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0125"
    );

    internal static readonly DiagnosticDescriptor InvalidScheduleExpiration = new(
        id: "ACTA0126",
        title: "Job schedule expiration must be whole",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0126"
    );

    internal static readonly DiagnosticDescriptor InvalidScheduleSource = new(
        id: "ACTA0127",
        title: "Job schedule source must be whole",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0127"
    );

    internal static readonly DiagnosticDescriptor InvalidScheduleBounds = new(
        id: "ACTA0129",
        title: "Job schedule bounds must be whole",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0129"
    );

    internal static readonly DiagnosticDescriptor InvalidPayloadFormat = new(
        id: "ACTA0131",
        title: "Payload format declarations must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0131"
    );

    internal static readonly DiagnosticDescriptor InvalidPayloadFormatUsage = new(
        id: "ACTA0132",
        title: "Payload format usage on [Job] must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0132"
    );

    internal static readonly DiagnosticDescriptor InvalidDurationUnitDescriptor = new(
        id: "ACTA0142",
        title: "Acta durations must use lowercase non-calendar units",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0142"
    );

    internal static readonly DiagnosticDescriptor CatchTakesControlFlow = new(
        id: "ACTA0151",
        title: "A catch can take Acta's control flow",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0151"
    );

    internal static readonly DiagnosticDescriptor InvalidDurableName = new(
        id: "ACTA0152",
        title: "A name a handler records can never be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0152"
    );

    internal static readonly DiagnosticDescriptor InvalidNamespace = new(
        id: "ACTA0153",
        title: "A job namespace's name must be valid",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0153"
    );

    internal static readonly DiagnosticDescriptor UndeclaredNamespace = new(
        id: "ACTA0154",
        title: "A project with jobs must declare its namespace",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0154"
    );

    internal static readonly DiagnosticDescriptor UndeclaredClassNamespace = new(
        id: "ACTA0155",
        title: "A job's class must declare its namespace when the project declares none",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0155"
    );

    internal static readonly DiagnosticDescriptor ManifestNameCollision = new(
        id: "ACTA0156",
        title: "A project's namespaces must give their manifests distinct names",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0156"
    );

    internal static readonly DiagnosticDescriptor ManifestNameInUse = new(
        id: "ACTA0159",
        title: "A type of the project must not have a generated manifest's name",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0159"
    );

    internal static readonly DiagnosticDescriptor DiscardedWaitOutcome = new(
        id: "ACTA0157",
        title: "Wait, child, and map outcomes should not be discarded",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0157"
    );

    internal static readonly DiagnosticDescriptor RepeatedStepName = new(
        id: "ACTA0158",
        title: "A step, a sleep or a signal wait in a loop needs a name for each pass",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0158"
    );

    internal static readonly DiagnosticDescriptor RepeatedStepKey = new(
        id: "ACTA0160",
        title: "A step a permanent job runs at every firing needs a key for each firing",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0160"
    );

    internal static readonly DiagnosticDescriptor UnstableDurableName = new(
        id: "ACTA0161",
        title: "A durable name or a key's discriminator holds a value that changes between executions",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0161"
    );

    internal static readonly DiagnosticDescriptor RacedWait = new(
        id: "ACTA0162",
        title: "Task.WhenAny is given a durable wait",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0162"
    );

    internal static readonly DiagnosticDescriptor StoredObject = new(
        id: "ACTA0163",
        title: "A stored value includes object, dynamic, a value tuple, a job handle or StagedJob",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0163"
    );

    internal static readonly DiagnosticDescriptor BorrowedResource = new(
        id: "ACTA0164",
        title: "A resource borrowed from a step is put under a using",
        messageFormat: "{0}",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0164"
    );
    internal static readonly DiagnosticDescriptor AsyncEnqueueOptions = new(
        id: "ACTA0165",
        title: "An enqueue options builder is asynchronous",
        messageFormat: "An asynchronous options builder returns before its options are ready. Await the values before configuring the enqueue.",
        category: "Acta",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: HelpBase + "acta0165"
    );
}
