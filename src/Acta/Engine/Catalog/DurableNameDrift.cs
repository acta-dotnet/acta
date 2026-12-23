using System.Collections.Immutable;

namespace Acta;

/// <summary>
/// What a build changes in the durable names of one job its namespace stores: the names it adds and removes, the steps
/// whose guard it changes, and the kinds that either manifest did not read in full, where the deploy cannot establish
/// compatibility. A removal is proven only in a kind the build read in full; in another kind the build may still record
/// the name where it could not be read.
/// </summary>
internal sealed class DurableNameDrift
{
    public readonly string JobName;
    public readonly IReadOnlyList<DurableNameChange> Changes;
    public readonly IReadOnlyList<string> Unknown;
    public readonly bool RemovalProven;

    public DurableNameDrift(string JobName, IReadOnlyList<DurableNameChange> Changes, IReadOnlyList<string> Unknown, bool RemovalProven)
    {
        this.JobName = JobName;
        this.Changes = Changes;
        this.Unknown = Unknown;
        this.RemovalProven = RemovalProven;
    }

    /// <summary>Whether <see cref="ContractDriftMode.Fail"/> refuses this drift.</summary>
    public bool Refusable => RemovalProven || Changes.Any(c => c.WeakensGuard);

    /// <summary>
    /// The drift of each job of <paramref name="descriptors"/> that <paramref name="stored"/> holds a manifest text for,
    /// in name order. A <c>sys.</c> job is Acta's own and is not compared, and a job with the same names, guards and
    /// unknown kinds in both manifests has none.
    /// </summary>
    public static IReadOnlyList<DurableNameDrift> Detect(
        IReadOnlyDictionary<string, string> stored,
        ImmutableArray<JobDescriptor> descriptors
    )
    {
        if (stored.Count == 0)
        {
            return [];
        }

        var drifts = new List<DurableNameDrift>();
        foreach (var descriptor in descriptors.OrderBy(d => d.JobName, StringComparer.Ordinal))
        {
            var jobName = descriptor.JobName;
            if (
                !NameSyntax.StartsWithSystemPrefix(jobName)
                && stored.TryGetValue(jobName, out var text)
                && Compare(jobName, DurableNameManifest.Parse(text), DurableNameManifest.Parse(DurableNameManifest.Of(descriptor)))
                    is { } drift
            )
            {
                drifts.Add(drift);
            }
        }

        return drifts;
    }

    /// <summary>The drift from <paramref name="stored"/> to <paramref name="build"/>, or null when both read the same names, guards and unknown kinds.</summary>
    public static DurableNameDrift? Compare(string jobName, DurableNameManifest stored, DurableNameManifest build)
    {
        var changes = new List<DurableNameChange>();
        foreach (var ((kind, name), guard) in stored.Guards)
        {
            if (!build.Guards.TryGetValue((kind, name), out var buildGuard))
            {
                changes.Add(new(DurableNameChange.Removed, kind, name, guard, null));
            }
            else if (!string.Equals(guard, buildGuard, StringComparison.Ordinal))
            {
                changes.Add(new(DurableNameChange.Guard, kind, name, guard, buildGuard));
            }
        }

        foreach (var ((kind, name), guard) in build.Guards)
        {
            if (!stored.Guards.ContainsKey((kind, name)))
            {
                changes.Add(new(DurableNameChange.Added, kind, name, null, guard));
            }
        }

        if (changes.Count == 0 && stored.Unknown.SetEquals(build.Unknown))
        {
            return null;
        }

        // Removals first, as the ones that can repeat or lose work.
        string[] order = [DurableNameChange.Removed, DurableNameChange.Added, DurableNameChange.Guard];
        return new(
            jobName,
            [
                .. changes
                    .OrderBy(c => Array.IndexOf(order, c.Change))
                    .ThenBy(c => c.Kind, StringComparer.Ordinal)
                    .ThenBy(c => c.Name, StringComparer.Ordinal),
            ],
            [.. stored.Unknown.Union(build.Unknown).Order(StringComparer.Ordinal)],
            changes.Any(c => c.Change == DurableNameChange.Removed && !build.Unknown.Contains(c.Kind))
        );
    }

    /// <summary>
    /// The changes of <paramref name="drifts"/> as one line a person reads, such as
    /// <c>send-invoice: removed step charge-card, added step charge</c>, or null when there are none.
    /// </summary>
    public static string? Summary(IReadOnlyList<DurableNameDrift> drifts)
    {
        var jobs = drifts
            .Where(d => d.Changes.Count > 0)
            .Select(d => $"{d.JobName}: {string.Join(", ", d.Changes.Select(c => $"{c.Label} {c.Kind} {c.Name}"))}")
            .ToList();
        return jobs.Count == 0 ? null : string.Join("; ", jobs);
    }
}
