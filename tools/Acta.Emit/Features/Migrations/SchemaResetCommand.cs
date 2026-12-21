using Acta.Emit.Features.Docs;
using Acta.Emit.Shared;

namespace Acta.Emit.Features.Migrations;

/// <summary>Deletes every committed migration, the snapshot, and the generated schema scripts
/// (composed from the migrations, so stale the moment they go), and nothing else. The next
/// `schema add` recreates the baseline. The one destructive command, so it is `--force`-gated, and it
/// refuses outright once a release has shipped.</summary>
internal static class SchemaResetCommand
{
    internal static int Run(bool force, string? repoRoot = null)
    {
        repoRoot ??= RepoRoot.Find();
        if (File.Exists(ReleasedContract.PathIn(repoRoot)))
        {
            Console.Error.WriteLine(
                $"schema reset is refused: {ReleasedContract.PathIn(repoRoot)} records migrations that a release shipped, "
                    + "and a released migration is never deleted."
            );
            return 2;
        }

        var files = MigrationFiles.AllMigrationSql(repoRoot).ToList();
        files.AddRange(ProvisionScriptEmitter.Scripts.Select(s => ProvisionScriptEmitter.PathFor(repoRoot, s)).Where(File.Exists));
        var snapshotPath = SnapshotFile.Path(repoRoot);

        if (!force)
        {
            Console.Error.WriteLine(
                $"schema reset would delete {files.Count} migration/provision file(s) and the snapshot at {snapshotPath}."
            );
            Console.Error.WriteLine("Re-run with --force. The repo will have no migrations until the next `schema add`.");
            return 2;
        }

        foreach (var file in files)
        {
            File.Delete(file);
        }
        if (File.Exists(snapshotPath))
        {
            File.Delete(snapshotPath);
        }
        Console.WriteLine(
            $"  deleted {files.Count} migration/provision file(s) and the snapshot. Run `schema add` to create the baseline."
        );
        return 0;
    }
}
