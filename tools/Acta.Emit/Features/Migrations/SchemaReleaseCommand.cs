using Acta.Emit.Shared;
using Acta.Emit.Shared.Model;
using Acta.Emit.Shared.Sql;

namespace Acta.Emit.Features.Migrations;

/// <summary>
/// Records what the tree ships as released, in <c>schema-released.json</c>. It runs once per release, in the candidate,
/// and refuses while the tree breaks anything an earlier release shipped, so the file can only grow.
/// </summary>
internal static class SchemaReleaseCommand
{
    internal static int Run(string? repoRoot = null, ReleaseBaseline? baseline = null)
    {
        repoRoot ??= RepoRoot.Find();
        var live = ReleasedContract.Capture(SchemaModel.Discover(), MigrationObjects.All(repoRoot), repoRoot);
        if (ReleaseGuard.Report(ReleaseGuard.Violations(repoRoot, live, baseline ?? ReleaseBaseline.FromGit(repoRoot))) > 0)
        {
            return 1;
        }

        var path = ReleasedContract.PathIn(repoRoot);
        File.WriteAllText(path, live.ToJson());
        Console.WriteLine($"  wrote {path}");
        return 0;
    }
}

/// <summary>What the guard asks of a tree, shared by <c>check</c>, <c>schema release</c> and <c>schema add</c>.</summary>
internal static class ReleaseGuard
{
    /// <summary>The committed released contract, or null before the first <c>schema release</c>.</summary>
    internal static ReleasedContract? Committed(string repoRoot) =>
        ReleasedContract.PathIn(repoRoot) is var path && File.Exists(path) ? ReleasedContract.Load(File.ReadAllText(path)) : null;

    /// <summary>
    /// Everything the tree breaks of what was released, one sentence each: what the committed file or
    /// <paramref name="baseline"/> holds and <paramref name="live"/> takes away or changes, and each migration the
    /// baseline does not hold that still carries a line <c>schema add</c> left for its author.
    /// </summary>
    internal static IReadOnlyList<string> Violations(string repoRoot, ReleasedContract live, ReleaseBaseline baseline)
    {
        var committed = Committed(repoRoot);
        return
        [
            .. (committed is null ? [] : ReleasedContract.Violations(committed, live))
                .Concat(ReleasedContract.Violations(baseline.Contract, live))
                .Distinct(StringComparer.Ordinal),
            .. from provider in ProviderCatalog.All
            from stem in MigrationFiles.Stems(repoRoot, provider.Token)
            where baseline.Contract.Migrations.GetValueOrDefault(provider.Token)?.ContainsKey(stem) != true
            where File.ReadLines(MigrationFiles.PathFor(repoRoot, provider.Token, stem)).Any(IsLeftForTheAuthor)
            select $"{provider.Token} {stem}: a WARNING or TODO line is left. Write what it asks for, then delete the line.",
        ];
    }

    /// <summary>Prints each sentence and where the rule is explained, and answers how many there were.</summary>
    internal static int Report(IReadOnlyList<string> broken)
    {
        foreach (var sentence in broken)
        {
            Console.Error.WriteLine($"  BROKEN:  {sentence}");
        }

        if (broken.Count > 0)
        {
            Console.Error.WriteLine(
                "           What a release shipped stays as it shipped, so a worker of every 1.x release runs on one database: "
                    + "CONTRIBUTING.md, \"Schema migrations\"."
            );
        }

        return broken.Count;
    }

    private static bool IsLeftForTheAuthor(string line) =>
        line.StartsWith("-- WARNING", StringComparison.Ordinal) || line.StartsWith("-- TODO", StringComparison.Ordinal);
}
