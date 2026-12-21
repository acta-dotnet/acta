using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Acta.Emit.Shared;
using Acta.Emit.Shared.Sql;

namespace Acta.Emit.Features.Migrations;

/// <summary>
/// The release a tree is checked against: the newest stable release tag HEAD descends from, read through git, which a
/// branch cannot rewrite. <paramref name="Contract"/> is the tag's own released file under the content hashes of the
/// migration files the tag holds; a tag older than the file gives those migrations alone. <paramref name="Complete"/>
/// says HEAD is itself a release, whose file must hold everything it ships.
/// </summary>
internal sealed partial record ReleaseBaseline(string Tag, ReleasedContract Contract, bool Complete)
{
    /// <summary>Where the contract is captured from: an uncommitted change here means the tree is being worked on.</summary>
    private static readonly string[] ContractPaths =
    [
        "src/Acta.SchemaModel",
        "src/Acta/Operations",
        "src/Acta/Schema",
        "tools/Acta.Emit/Shared/Sql",
        .. ProviderCatalog.All.Select(provider => MigrationFiles.Folder(provider.Token)),
    ];

    /// <summary>
    /// A stable tag at HEAD with <see cref="ContractPaths"/> clean is the release being made: it is checked against the
    /// release before it, and its file must be complete. With a change there the tree is past that tag, which is then
    /// the baseline. A pre-release tag is never one.
    /// </summary>
    internal static ReleaseBaseline FromGit(string repoRoot)
    {
        var atHead = Lines(Git(repoRoot, "tag", "--points-at", "HEAD")).Where(IsStable).ToHashSet(StringComparer.Ordinal);
        var complete = atHead.Count > 0 && Git(repoRoot, ["status", "--porcelain", "--", .. ContractPaths]).Length == 0;
        var tag = Lines(Git(repoRoot, "tag", "--merged", "HEAD"))
            .Where(IsStable)
            .OrderByDescending(t => Version.Parse(t[1..]))
            .FirstOrDefault(t => !complete || !atHead.Contains(t))
            ?? throw new InvalidOperationException(
                "No earlier stable release tag is an ancestor of HEAD, so there is no release to check against. "
                    + "Run `git fetch --tags`, with `--unshallow` in a shallow clone."
            );

        var migrations = ProviderCatalog.All.ToDictionary(
            provider => provider.Token,
            IReadOnlyDictionary<string, string> (provider) =>
                Lines(Git(repoRoot, "ls-tree", "-r", "--name-only", tag, "--", MigrationFiles.Folder(provider.Token)))
                    .Where(path => Path.GetFileName(path).StartsWith('M') && path.EndsWith(".sql", StringComparison.Ordinal))
                    .ToDictionary(
                        path => Path.GetFileNameWithoutExtension(path),
                        path => SqlObject.HashOf(Git(repoRoot, "show", $"{tag}:{path}"))
                    ),
            StringComparer.Ordinal
        );
        var released =
            Git(repoRoot, "ls-tree", "--name-only", tag, "--", ReleasedContract.RepoPath).Length > 0
                ? ReleasedContract.Load(Git(repoRoot, "show", $"{tag}:{ReleasedContract.RepoPath}"))
                : ReleasedContract.Empty;
        return new ReleaseBaseline(tag, released with { Migrations = migrations }, complete);
    }

    private static bool IsStable(string tag) => StableTag().IsMatch(tag);

    private static string[] Lines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>What git prints for <paramref name="arguments"/> in <paramref name="repoRoot"/>; a failed command throws with git's own words.</summary>
    internal static string Git(string repoRoot, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var git = Process.Start(start)!;
        var errors = git.StandardError.ReadToEndAsync();
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0
            ? output
            : throw new InvalidOperationException(
                $"git {string.Join(' ', arguments)} failed, and what was released is read from a release tag through git: "
                    + errors.Result.Trim()
            );
    }

    [GeneratedRegex(@"^v\d+\.\d+\.\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex StableTag();
}
