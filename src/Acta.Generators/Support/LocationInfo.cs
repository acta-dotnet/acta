using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Acta.Generators;

/// <summary>
/// Equatable snapshot of <see cref="Location"/>; raw <see cref="Location"/> references the
/// host compilation and breaks incremental caching.
/// </summary>
internal readonly record struct LocationInfo(string FilePath, TextSpan TextSpan, LinePositionSpan LineSpan)
{
    public static LocationInfo From(Location location)
    {
        var line = location.GetLineSpan();
        return new LocationInfo(line.Path, location.SourceSpan, line.Span);
    }

    public Location ToLocation() => string.IsNullOrEmpty(FilePath) ? Location.None : Location.Create(FilePath, TextSpan, LineSpan);
}
