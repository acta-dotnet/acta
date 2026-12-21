using Acta.Emit.Features.Migrations;
using Acta.Emit.Shared.Sql;
using Xunit;

namespace Acta.Tests.Emit;

/// <summary>
/// Which release a tree is checked against, held on a scratch git repository, since no test over plain inputs can
/// catch a wrong choice of tag (CONTRIBUTING.md, "Schema migrations").
/// </summary>
public sealed class ReleaseBaselineTests : IDisposable
{
    private const string Init = "M20260101000000_init";

    // Two releases in the one order that reading a version as text gets wrong.
    private const string Earlier = "v1.0.9";
    private const string Later = "v1.0.10";

    private static readonly string Migrations = MigrationFiles.Folder("pg");
    private static readonly ReleasedTable Orders = new("orders", "pk_orders(order_id)", [], []);

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"acta-tag-{Guid.NewGuid():N}");

    public ReleaseBaselineTests()
    {
        Directory.CreateDirectory(_root);
        Git("init", "--quiet");
        // The scratch repository's own settings, so the test reads the same on every machine.
        Git("config", "user.name", "Acta tests");
        Git("config", "user.email", "tests@acta.invalid");
        Git("config", "commit.gpgsign", "false");
        Git("config", "tag.gpgsign", "false");
        Git("config", "core.autocrlf", "false");
    }

    public void Dispose()
    {
        // Git marks its object files read-only, which a recursive delete refuses on Windows.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void The_baseline_is_the_newest_stable_tag_before_the_tree_and_never_the_release_being_made()
    {
        Write($"{Migrations}/{Init}.sql", "CREATE TABLE orders (order_id BIGINT);\n");
        Commit("first release");
        Git("tag", Earlier);

        // A candidate edits the released migration and is tagged as a pre-release: the baseline stays the stable tag.
        Write($"{Migrations}/{Init}.sql", "CREATE TABLE orders (order_id INT);\n");
        Write(ReleasedContract.RepoPath, (TreeContract() with { Tables = [Orders] }).ToJson());
        Commit("candidate");
        Git("tag", $"{Later}-rc.1");
        Assert.Equal((Earlier, false), Baseline());

        // The stable tag on that same commit is the release being made: it is held to the release before it, which
        // holds no released file and names the edit, and its own file must be complete.
        Git("tag", Later);
        Assert.Equal((Earlier, true), Baseline());

        // A change outside the paths the contract is read from leaves that commit the release being made.
        Write("docs/release-notes.md", "The release's notes.\n");
        Assert.Equal((Earlier, true), Baseline());
        var before = ReleaseBaseline.FromGit(_root).Contract;
        Assert.Empty(before.Tables);
        Assert.Equal(
            [$"pg: the released migration {Init} was edited. A change ships as a new migration."],
            ReleasedContract.Violations(before, TreeContract())
        );

        // Work that starts on the tagged commit is past that release, before its first commit and after it.
        Write($"{Migrations}/M20260201000000_add_note.sql", "ALTER TABLE orders ADD note TEXT;\n");
        Write(ReleasedContract.RepoPath, TreeContract().ToJson());
        Assert.Equal((Later, false), Baseline());
        Commit("next");
        Assert.Equal((Later, false), Baseline());

        // From here the baseline is the file the tag holds, whatever the tree's file says by now, under the hashes of
        // the migrations the tag holds.
        var baseline = ReleaseBaseline.FromGit(_root).Contract;
        Assert.Equal("orders", Assert.Single(baseline.Tables).Table);
        Assert.Equal(SqlObject.HashOf("CREATE TABLE orders (order_id INT);\n"), baseline.Migrations["pg"][Init]);
        Assert.DoesNotContain("M20260201000000_add_note", baseline.Migrations["pg"].Keys);
    }

    [Fact]
    public void A_repository_with_no_earlier_stable_tag_stops_the_check_and_names_the_cure()
    {
        Write($"{Migrations}/{Init}.sql", "CREATE TABLE orders (order_id BIGINT);\n");
        Commit("no release yet");
        Git("tag", "v1.0.0-rc.1");

        var stop = Assert.Throws<InvalidOperationException>(() => ReleaseBaseline.FromGit(_root));

        Assert.Contains("git fetch --tags", stop.Message, StringComparison.Ordinal);
    }

    private (string Tag, bool Complete) Baseline()
    {
        var baseline = ReleaseBaseline.FromGit(_root);
        return (baseline.Tag, baseline.Complete);
    }

    /// <summary>The scratch tree's contract: its PostgreSQL migrations by content hash, and nothing else.</summary>
    private ReleasedContract TreeContract() =>
        ReleasedContract.Empty with
        {
            Migrations = new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["pg"] = MigrationFiles
                    .Stems(_root, "pg")
                    .ToDictionary(stem => stem, stem => SqlObject.HashOf(File.ReadAllText(MigrationFiles.PathFor(_root, "pg", stem)))),
            },
        };

    private void Write(string path, string text)
    {
        var file = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private void Commit(string message)
    {
        Git("add", "--all");
        Git("commit", "--quiet", "--message", message);
    }

    private void Git(params string[] arguments) => ReleaseBaseline.Git(_root, arguments);
}
