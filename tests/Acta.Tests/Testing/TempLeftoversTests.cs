using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Testing;

public sealed class TempLeftoversTests
{
    private static readonly DateTime Cutoff = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_sweep_removes_an_old_test_database_with_its_side_files_and_an_old_test_folder_and_nothing_else()
    {
        var folder = Directory.CreateTempSubdirectory("acta-leftovers-").FullName;
        try
        {
            var old = Guid.NewGuid().ToString("N");
            var live = Guid.NewGuid().ToString("N");
            string[] swept = [$"acta-cli-read-{old}.db", $"acta-cli-read-{old}.db-wal", $"acta-cli-read-{old}.db-shm"];
            string[] kept =
            [
                // Written after the cutoff, and its database with it: a run that is still going.
                $"acta-conformance-{live}.db",
                $"acta-conformance-{live}.db-wal",
                // Not a test's name: a developer's own database, a log, a guid that is too short.
                "acta-local.db",
                "acta-tests.log",
                $"acta-cli-read-{old[..12]}.db",
                $"other-cli-read-{old}.db",
            ];
            foreach (var name in swept.Concat(kept))
            {
                File.WriteAllText(Path.Combine(folder, name), "");
                File.SetLastWriteTimeUtc(Path.Combine(folder, name), Cutoff.AddDays(-1));
            }
            File.SetLastWriteTimeUtc(Path.Combine(folder, $"acta-conformance-{live}.db-wal"), Cutoff.AddMinutes(1));
            var oldFolder = Directory.CreateDirectory(Path.Combine(folder, $"acta-cmd-{old}"));
            File.WriteAllText(Path.Combine(oldFolder.FullName, "Program.cs"), "");
            oldFolder.LastWriteTimeUtc = Cutoff.AddDays(-1);

            TempLeftovers.Sweep(folder, Cutoff);

            Assert.Equal(kept.Order(), Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).Order());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
