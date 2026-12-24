using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Acta.Generators;

/// <summary>
/// Equatable snapshot of a <see cref="Location"/>. The raw one holds its syntax tree, so after any edit of its file the
/// same place compares unequal and what was cached with it runs again.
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
