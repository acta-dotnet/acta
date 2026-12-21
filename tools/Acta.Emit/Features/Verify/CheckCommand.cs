using System.Text.Json;
using Acta.Emit.Features.Docs;
using Acta.Emit.Features.Learn;
using Acta.Emit.Features.Migrations;
using Acta.Emit.Shared;
using Acta.Emit.Shared.Model;
using Acta.Emit.Shared.Sql;

namespace Acta.Emit.Features.Verify;

/// <summary>
/// Drift gate. Verifies the generated reference docs are current, that the how-tos emit and their table is the one
/// emitted, that the committed snapshot still
/// equals the live model (i.e. no entity, routine, or view change is missing a `schema add`), and that the tree
/// breaks nothing a release shipped. Migration SQL
/// is hand-edited history and is not compared against the model; the round-trip conformance test is what
/// proves the applied history reconstructs it.
/// </summary>
internal static class CheckCommand
{
    /// <summary>
    /// <paramref name="release"/> also asks that the released file hold everything the tree ships, which a stable
    /// release tag at HEAD asks by itself.
    /// </summary>
    internal static int Run(string? repoRoot = null, ReleaseBaseline? baseline = null, bool release = false)
    {
        repoRoot ??= RepoRoot.Find();
        var model = SchemaModel.Discover();
        var objects = MigrationObjects.All(repoRoot);
        var drifted = 0;

        (string Path, string Expected)[] artifacts =
        [
            (Path.Combine(repoRoot, "docs", "reference", "data-model.md"), DataModelEmitter.EmitDataModelReference(model)),
            (Path.Combine(repoRoot, "docs", "reference", "code-families.md"), CodeFamilyEmitter.EmitCodes()),
            .. ProvisionScriptEmitter.Scripts.Select(s =>
                (ProvisionScriptEmitter.PathFor(repoRoot, s), ProvisionScriptEmitter.Emit(repoRoot, s))
            ),
        ];
        foreach (var (path, expected) in artifacts)
        {
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"  MISSING: {path}");
                drifted++;
            }
            else if (!NewlineEqual(File.ReadAllText(path), expected))
            {
                Console.Error.WriteLine($"  DRIFT:   {path} (run `Acta.Emit docs`)");
                drifted++;
            }
            else
            {
                Console.WriteLine($"  ok:      {path}");
            }
        }

        drifted += LearnEmitter.Check(repoRoot);

        var snapshotPath = SnapshotFile.Path(repoRoot);
        if (!File.Exists(snapshotPath))
        {
            Console.Error.WriteLine($"  MISSING: {snapshotPath}: no migrations; run `schema add`.");
            drifted++;
        }
        else
        {
            var live = SchemaSnapshot.Capture(model, objects);
            var committed = SchemaSnapshot.Load(snapshotPath);
            if (Canon(live) != Canon(committed))
            {
                Console.Error.WriteLine("  DRIFT:   snapshot != live model: run `schema add --name <n>`.");
                // Name the routine or view behind the drift, which the entity warnings never mention.
                foreach (var (dialect, changes) in SchemaDiff.Compute(committed, live).Objects)
                {
                    foreach (var name in changes.Changed)
                    {
                        Console.Error.WriteLine($"           {dialect} {name} is new or changed since the last migration.");
                    }
                    foreach (var name in changes.Removed)
                    {
                        Console.Error.WriteLine($"           {dialect} {name} is gone from the source SQL; the migration needs its drop.");
                    }
                }
                drifted++;
            }
            else
            {
                Console.WriteLine("  ok:      snapshot == model, routines, and views");
            }
        }

        var releasedPath = ReleasedContract.PathIn(repoRoot);
        if (ReleaseGuard.Committed(repoRoot) is not { } released)
        {
            Console.Error.WriteLine($"  MISSING: {releasedPath}: it records what the releases shipped, and no change deletes it.");
            drifted++;
        }
        else
        {
            baseline ??= ReleaseBaseline.FromGit(repoRoot);
            var shipping = ReleasedContract.Capture(model, objects, repoRoot);
            var broken = ReleaseGuard.Report(ReleaseGuard.Violations(repoRoot, shipping, baseline));
            if (broken == 0 && (release || baseline.Complete) && released.ToJson() != shipping.ToJson())
            {
                Console.Error.WriteLine($"  DRIFT:   {releasedPath} lacks something this release ships: run `schema release`.");
                broken++;
            }
            if (broken == 0)
            {
                Console.WriteLine($"  ok:      nothing released is broken (against {baseline.Tag})");
            }
            drifted += broken;
        }

        if (drifted > 0)
        {
            Console.Error.WriteLine($"Drift detected in {drifted} artifact(s).");
            return 1;
        }
        return 0;
    }

    internal static bool NewlineEqual(string a, string b) =>
        string.Equals(a.ReplaceLineEndings("\n"), b.ReplaceLineEndings("\n"), StringComparison.Ordinal);

    private static string Canon(SchemaSnapshot s) =>
        JsonSerializer.Serialize(s, SchemaSnapshotJsonContext.Default.SchemaSnapshot).ReplaceLineEndings("\n");
}
