using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Acta.Generators;

internal static class DiagnosticInfoExtensions
{
    /// <summary>Adds the diagnostic <paramref name="descriptor"/> reports at <paramref name="location"/>.</summary>
    public static void Add(
        this ImmutableArray<DiagnosticInfo>.Builder diagnostics,
        DiagnosticDescriptor descriptor,
        LocationInfo location,
        string message
    ) => diagnostics.Add(new DiagnosticInfo(descriptor, location, message));
}
