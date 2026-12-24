using System.Collections.Immutable;
using Microsoft.Extensions.Logging;

namespace Acta;

/// <summary>
/// One contract change found at registration: a stored definition whose contract columns differ from the incoming
/// descriptor.
/// </summary>
internal sealed class ContractDrift
{
    public readonly string JobName;
    public readonly DefinitionContract Stored;
    public readonly DefinitionContract Incoming;

    public ContractDrift(string JobName, DefinitionContract Stored, DefinitionContract Incoming)
    {
        this.JobName = JobName;
        this.Stored = Stored;
        this.Incoming = Incoming;
    }
}

/// <summary>
/// Compares incoming descriptor contracts against the stored rows and reports the changes.
/// Pure: callers decide whether to warn or fail based on <see cref="ContractDriftMode"/>.
/// </summary>
internal static class ContractDriftDetector
{
    public static IReadOnlyList<ContractDrift> Detect(
        ImmutableArray<JobDescriptor> descriptors,
        IReadOnlyCollection<StoredDefinitionContract> stored
    )
    {
        if (descriptors.IsDefaultOrEmpty || stored.Count == 0)
        {
            return [];
        }

        var storedByName = new Dictionary<string, StoredDefinitionContract>(stored.Count, StringComparer.Ordinal);
        foreach (var s in stored)
        {
            storedByName[s.DefinitionName] = s;
        }

        var drifts = new List<ContractDrift>();
        foreach (var descriptor in descriptors)
        {
            if (!storedByName.TryGetValue(descriptor.JobName, out var existing))
            {
                continue;
            }

            var incoming = JobDefinitionRegistration.ContractOf(descriptor);
            if (incoming != existing.Contract)
            {
                drifts.Add(new ContractDrift(descriptor.JobName, existing.Contract, incoming));
            }
        }

        return drifts;
    }
}

/// <summary>
/// Applies <see cref="ContractDriftMode"/> to the drift a deploy found in one namespace: under Fail a changed payload
/// contract, a proven removal of a durable name, or a step that lost its at-most-once guard refuses the deploy unless it
/// is forced, and a deploy that commits drift warns of it. The payload warning is framed as live contract drift, not
/// corruption of already-enqueued rows.
/// </summary>
internal static class ContractDriftPolicy
{
    public static bool Refuses(
        ContractDriftMode mode,
        bool force,
        IReadOnlyList<ContractDrift> payload,
        IReadOnlyList<DurableNameDrift> names
    ) => mode == ContractDriftMode.Fail && !force && (payload.Count > 0 || names.Any(n => n.Refusable));

    /// <summary>
    /// What <see cref="ContractDriftMode.Fail"/> refuses in one namespace, job by job, in the words of the warnings and
    /// of the dry run: <c>send-invoice: input type A -> B; ship-order: removed step charge, added step charge-card</c>.
    /// </summary>
    public static string Refused(IReadOnlyList<ContractDrift> payload, IReadOnlyList<DurableNameDrift> names) =>
        string.Join(
            "; ",
            payload
                .Select(p => $"{p.JobName}: {Changes(p.Stored, p.Incoming)}")
                .Append(DurableNameDrift.Summary([.. names.Where(n => n.Refusable)]))
                .Where(part => part is not null)
        );

    /// <summary>Warns of each drift a deploy wrote in <paramref name="ns"/>.</summary>
    public static void Warn(ILogger log, string ns, IReadOnlyList<ContractDrift> payload, IReadOnlyList<DurableNameDrift> names)
    {
        if (!log.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        foreach (var drift in payload)
        {
            ActaLog.PayloadContractDrift(log, drift.JobName, ns, Changes(drift.Stored, drift.Incoming));
        }

        foreach (var drift in names)
        {
            var removed = drift.Changes.Where(c => c.Change == DurableNameChange.Removed).Select(c => $"{c.Kind} {c.Name}").ToList();
            if (removed.Count > 0)
            {
                ActaLog.DurableNamesRemoved(log, drift.JobName, ns, string.Join(", ", removed));
            }

            var weakened = drift.Changes.Where(c => c.WeakensGuard).Select(c => c.Name).ToList();
            if (weakened.Count > 0)
            {
                ActaLog.StepGuardsWeakened(log, drift.JobName, ns, string.Join(", ", weakened));
            }
        }
    }

    /// <summary>Each contract part that differs, with its stored and its new value, such as <c>input type A -> B</c>.</summary>
    public static string Changes(DefinitionContract stored, DefinitionContract incoming)
    {
        var changes = new List<string>(4);
        if (stored.InputTypeName != incoming.InputTypeName)
        {
            changes.Add($"input type {stored.InputTypeName} -> {incoming.InputTypeName}");
        }
        if (stored.InputFormatId != incoming.InputFormatId || stored.InputFormatName != incoming.InputFormatName)
        {
            changes.Add($"input format {stored.InputFormatName} -> {incoming.InputFormatName}");
        }
        if (stored.ResultTypeName != incoming.ResultTypeName)
        {
            changes.Add($"result type {stored.ResultTypeName ?? "none"} -> {incoming.ResultTypeName ?? "none"}");
        }
        if (stored.ResultFormatId != incoming.ResultFormatId || stored.ResultFormatName != incoming.ResultFormatName)
        {
            changes.Add($"result format {stored.ResultFormatName} -> {incoming.ResultFormatName}");
        }
        return string.Join(", ", changes);
    }
}
