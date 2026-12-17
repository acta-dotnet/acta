using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using static Acta.Generators.ActaManifestGenerator;
using static Acta.Generators.ManifestSourceWriter;

namespace Acta.Generators;

/// <summary>
/// A project's manifests, one per namespace its jobs run in. A job runs in the namespace its class declares, else the
/// nearest containing class's, else the assembly's.
/// </summary>
internal static class ManifestNamespaces
{
    /// <summary>One manifest: its type name, the namespace its jobs run in, and those jobs.</summary>
    internal sealed record Manifest(string TypeName, string JobNamespace, ImmutableArray<DiscoveredJob> Jobs);

    /// <summary>
    /// The manifests in namespace order, or none when the project has no job or a namespace error, each reported here: an
    /// invalid name (ACTA0153), a job with no namespace (ACTA0154, ACTA0155), two namespaces that give their manifests
    /// one name (ACTA0156), or a type of the project that has a manifest's name (ACTA0159).
    /// </summary>
    internal static Manifest[] Split(
        SourceProductionContext spc,
        ImmutableArray<DiscoveredJob> jobs,
        DeclaredNamespace? assemblyNamespace,
        ImmutableArray<DeclaredNamespace> classNamespaces,
        ImmutableArray<OwnType> manifestNamed,
        string rootNamespace,
        bool isFrameworkAssembly
    )
    {
        // ACTA0153: a namespace no worker could run in stops every manifest, whose names and calls it would give, whether
        // or not a job runs in it.
        var failed = false;
        if (assemblyNamespace is not null && !KebabName.IsValid(assemblyNamespace.Name, maxLength: 64))
        {
            ReportDiagnostic(spc, ManifestDiagnostics.InvalidJobNamespace(assemblyNamespace, onAssembly: true));
            failed = true;
        }
        foreach (var declared in classNamespaces.Where(d => !KebabName.IsValid(d.Name, maxLength: 64)))
        {
            ReportDiagnostic(spc, ManifestDiagnostics.InvalidJobNamespace(declared, onAssembly: false));
            failed = true;
        }
        if (failed || jobs.IsDefaultOrEmpty)
        {
            return [];
        }

        // The framework's own jobs run in every worker's namespace, so its assembly declares none: its manifest is ActaJobs,
        // carries "default", and registers in no namespace.
        if (isFrameworkAssembly && assemblyNamespace is null)
        {
            return [new Manifest("ActaJobs", "default", jobs)];
        }

        // ACTA0154: nothing in the project declares a namespace, which names the manifest and rides every call.
        if (assemblyNamespace is null && classNamespaces.IsDefaultOrEmpty)
        {
            ReportDiagnostic(spc, ManifestDiagnostics.UndeclaredJobNamespace(First(jobs)));
            return [];
        }

        var placed = jobs.Select(j => (Job: j, Declared: j.ClassNamespace ?? assemblyNamespace)).ToArray();
        foreach (
            var handlerClass in placed
                .Where(p => p.Declared is null)
                .Select(p => p.Job)
                .GroupBy(j => j.HandlerType, SymbolEqualityComparer.Default)
        )
        {
            ReportDiagnostic(
                spc,
                new DiagnosticRecord(
                    ManifestDiagnostics.UndeclaredClassNamespace,
                    "This job's class declares no namespace and the project has no default. Add [JobNamespace(\"...\")] to the class, or [assembly: JobNamespace(\"...\")] for the classes that declare none.",
                    First(handlerClass).Location
                )
            );
            failed = true;
        }
        if (failed)
        {
            return [];
        }

        var manifests = placed
            .GroupBy(p => p.Declared!.Name, StringComparer.Ordinal)
            .Select(g => new Manifest(ManifestTypeName(rootNamespace, g.Key), g.Key, [.. g.Select(p => p.Job)]))
            .OrderBy(m => m.JobNamespace, StringComparer.Ordinal)
            .ToArray();

        // Names that differ only in case collide too: the compiler takes one generated file per name, ignoring case.
        foreach (var clash in manifests.GroupBy(m => m.TypeName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var names = clash.Select(m => $"\"{m.JobNamespace}\"").ToArray();
            var message =
                $"Namespaces {string.Join(", ", names.Take(names.Length - 1))} and {names.Last()} cannot share a project: their manifests would be named alike ({clash.First().TypeName}). Rename {(names.Length == 2 ? "one" : "all but one")} of them.";
            foreach (var manifest in clash)
            {
                var declared = placed
                    .Select(p => p.Declared!)
                    .Where(d => d.Name == manifest.JobNamespace)
                    .OrderBy(d => d.Location.FilePath, StringComparer.Ordinal)
                    .ThenBy(d => d.Location.TextSpan.Start)
                    .First();
                ReportDiagnostic(
                    spc,
                    new DiagnosticRecord(ManifestDiagnostics.ManifestNameCollision, message, declared.Location.ToLocation())
                );
            }
            failed = true;
        }

        // ACTA0159: the manifest is a type of the root namespace, so a type the project declares there under the same
        // name is a second definition, which the compiler reports in the generated file and without the reason.
        foreach (var manifest in manifests)
        {
            foreach (var own in manifestNamed.Where(t => t.Name == manifest.TypeName && t.Namespace == rootNamespace))
            {
                ReportDiagnostic(spc, ManifestDiagnostics.ManifestNameTaken(own, manifest.JobNamespace));
                failed = true;
            }
        }

        return failed ? [] : manifests;
    }

    /// <summary>The first of <paramref name="jobs"/> by file and position, whatever order the compiler lists files in.</summary>
    private static DiscoveredJob First(IEnumerable<DiscoveredJob> jobs) =>
        jobs.OrderBy(j => j.Location.SourceTree?.FilePath, StringComparer.Ordinal).ThenBy(j => j.Location.SourceSpan.Start).First();
}
