using Microsoft.CodeAnalysis;

namespace Acta.Generators;

/// <summary>
/// Equatable diagnostic payload: the incremental pipeline replays it on cache hits. Every descriptor is a static field,
/// so a replayed payload holds the same instance.
/// </summary>
internal readonly record struct DiagnosticInfo(DiagnosticDescriptor Descriptor, LocationInfo Location, string Message)
{
    public Diagnostic ToDiagnostic() => Diagnostic.Create(Descriptor, Location.ToLocation(), Message);
}
