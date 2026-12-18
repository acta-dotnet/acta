using System.Text.RegularExpressions;

namespace Acta.Tests.Conformance.Testing;

/// <summary>
/// Removes what earlier test runs left in the temp folder. A test names the files and folders it creates there
/// <c>acta-&lt;kind&gt;-&lt;guid&gt;</c>, and a killed run, or a SQLite file still open when its process ends, leaves them
/// behind: the conformance database alone is megabytes a run. An assembly fixture, so a suite sweeps once as it starts.
/// </summary>
public sealed partial class TempLeftovers
{
    /// <summary>Younger entries may belong to a run still going, which on Linux loses a file deleted under it.</summary>
    private static readonly TimeSpan Untouched = TimeSpan.FromHours(1);

    public TempLeftovers() => Sweep(Path.GetTempPath(), DateTime.UtcNow - Untouched);

    /// <summary>
    /// Deletes the test entries of <paramref name="folder"/> last written before <paramref name="cutoffUtc"/>. A database
    /// and its WAL, index and journal share the name before the first dot and go together or stay together.
    /// </summary>
    internal static void Sweep(string folder, DateTime cutoffUtc)
    {
        var families = new DirectoryInfo(folder)
            .EnumerateFileSystemInfos("acta-*")
            .Where(entry => TestName().IsMatch(entry.Name))
            .GroupBy(entry => entry.Name.Split('.')[0], StringComparer.Ordinal)
            .Where(family => family.All(entry => entry.LastWriteTimeUtc < cutoffUtc));
        foreach (var entry in families.SelectMany(family => family))
        {
            try
            {
                if (entry is DirectoryInfo directory)
                {
                    directory.Delete(recursive: true);
                }
                else
                {
                    entry.Delete();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Open in a process that is still running: a later sweep takes it.
            }
        }
    }

    [GeneratedRegex(@"^acta-[a-z-]+-[0-9a-f]{32}(\.db(-wal|-shm|-journal)?)?$")]
    private static partial Regex TestName();
}
