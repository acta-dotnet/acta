using Acta.Emit.Features.Migrations;
using Acta.Emit.Features.Verify;
using Acta.Emit.Shared;
using Acta.Emit.Shared.Model;
using Acta.Emit.Shared.Sql;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Emit;

// These drive the reset/add/check commands against a throwaway repo root so they never touch the
// real provider Migrations trees. SchemaModel.Discover() always reads the live entity assembly. Migrations
// are provider-owned: each lands as a bare M{yyyyMMddHHmmss}_{name}.sql under src/Acta.{Provider}/Migrations.
public sealed class SchemaCommandsTests : IDisposable
{
    private static readonly DateTime First = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Second = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Third = new(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The release tag of a repository that has released nothing: the commands need no git under a throwaway root.</summary>
    private static readonly ReleaseBaseline NoRelease = new("v0.0.0", ReleasedContract.Empty, Complete: false);

    private readonly string _root;

    public SchemaCommandsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"acta-cmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);

        // Docs emission resolves each code family by locating src/Acta/<Area>/<Name>.cs by file name
        // only; mirror the real tree as empty files so the throwaway root resolves the same areas.
        var actaRoot = Path.Combine(IntegrationConfig.FindRepoRoot(), "src", "Acta");
        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        foreach (var file in Directory.EnumerateFiles(actaRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(actaRoot, file);
            if (relative.Split(separators).Any(part => part is "bin" or "obj"))
            {
                continue;
            }

            var target = Path.Combine(_root, "src", "Acta", relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Create(target).Dispose();
        }

        // Migration and provision-script emission read the routine and view sources, so the SQL files
        // are mirrored verbatim. The migrations are the commands' own to write.
        CopySql(_root, path => !path.Contains("/Migrations/", StringComparison.Ordinal));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Copies every <c>.sql</c> file under <c>src/</c> that passes the filter to the same relative path under a throwaway root.</summary>
    internal static void CopySql(string root, Func<string, bool> include)
    {
        var source = IntegrationConfig.FindRepoRoot();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(source, "src"), "*.sql", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            if (
                relative.Contains("/bin/", StringComparison.Ordinal)
                || relative.Contains("/obj/", StringComparison.Ordinal)
                || !include(relative)
            )
            {
                continue;
            }

            var target = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    [Fact]
    public void Add_without_a_name_writes_an_init_baseline_per_provider_and_the_snapshot()
    {
        Assert.Equal(0, SchemaAddCommand.Run(name: null, repoRoot: _root, now: First));

        Assert.True(File.Exists(MigrationFiles.PathFor(_root, "pg", "M20260101000000_init")));
        Assert.True(File.Exists(MigrationFiles.PathFor(_root, "mssql", "M20260101000000_init")));
        Assert.True(File.Exists(MigrationFiles.PathFor(_root, "sqlite", "M20260101000000_init")));
        Assert.NotEmpty(SchemaSnapshot.Load(SnapshotFile.Path(_root)).Entities);
    }

    [Fact]
    public void Add_with_a_name_before_the_baseline_is_refused()
    {
        Assert.Equal(2, SchemaAddCommand.Run(name: "first", repoRoot: _root, now: First));
        Assert.Empty(MigrationFiles.Stems(_root, "pg"));
    }

    [Fact]
    public void A_late_joining_provider_gets_a_full_baseline_under_the_runs_stem()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        File.Delete(MigrationFiles.PathFor(_root, "sqlite", "M20260101000000_init"));

        Assert.Equal(0, SchemaAddCommand.Run(name: "join_sqlite", repoRoot: _root, now: Second));

        Assert.Equal(["M20260102000000_join_sqlite"], MigrationFiles.Stems(_root, "sqlite"));
        Assert.Contains(
            "CREATE TABLE IF NOT EXISTS {{schema}}.jobs",
            File.ReadAllText(MigrationFiles.PathFor(_root, "sqlite", "M20260102000000_join_sqlite"))
        );
        Assert.Equal(["M20260101000000_init", "M20260102000000_join_sqlite"], MigrationFiles.Stems(_root, "pg"));
    }

    [Fact]
    public void Add_with_no_change_after_the_baseline_is_a_noop()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        Assert.Equal(0, SchemaAddCommand.Run(name: "second", repoRoot: _root, now: Second));
        Assert.All(ProviderCatalog.All, p => Assert.Equal(["M20260101000000_init"], MigrationFiles.Stems(_root, p.Token)));
    }

    [Fact]
    public void Add_without_a_name_after_the_baseline_is_refused()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        Assert.Equal(2, SchemaAddCommand.Run(name: null, repoRoot: _root, now: Second));
    }

    [Fact]
    public void Add_refuses_a_name_a_migration_already_carries()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        File.Delete(MigrationFiles.PathFor(_root, "sqlite", "M20260101000000_init"));
        SchemaAddCommand.Run(name: "join_sqlite", repoRoot: _root, now: Second);

        Assert.Equal(2, SchemaAddCommand.Run(name: "join_sqlite", repoRoot: _root, now: Third));
        Assert.Equal(2, SchemaAddCommand.Run(name: "init", repoRoot: _root, now: Third));
        Assert.Equal(["M20260101000000_init", "M20260102000000_join_sqlite"], MigrationFiles.Stems(_root, "pg"));
    }

    [Fact]
    public void Force_replaces_the_migration_that_carries_the_name_under_the_runs_instant()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);

        Assert.Equal(0, SchemaAddCommand.Run(name: "init", repoRoot: _root, now: Second, force: true));

        Assert.All(ProviderCatalog.All, p => Assert.Equal(["M20260102000000_init"], MigrationFiles.Stems(_root, p.Token)));
    }

    [Fact]
    public void Force_with_nothing_to_rediff_refuses_and_keeps_the_migration()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        foreach (var provider in ProviderCatalog.All)
        {
            File.WriteAllText(MigrationFiles.PathFor(_root, provider.Token, "M20260102000000_extra"), "-- extra");
        }

        Assert.Equal(2, SchemaAddCommand.Run(name: "extra", repoRoot: _root, now: Third, force: true));

        Assert.All(ProviderCatalog.All, p =>
            Assert.Equal(["M20260101000000_init", "M20260102000000_extra"], MigrationFiles.Stems(_root, p.Token))
        );
    }

    [Fact]
    public void Add_rejects_a_non_snake_case_name()
    {
        Assert.Equal(2, SchemaAddCommand.Run(name: "AddX", repoRoot: _root));
    }

    [Fact]
    public void Reset_without_force_keeps_files()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        Assert.Equal(2, SchemaResetCommand.Run(force: false, repoRoot: _root));
        Assert.True(File.Exists(MigrationFiles.PathFor(_root, "pg", "M20260101000000_init")));
    }

    [Fact]
    public void Reset_force_deletes_migrations_and_snapshot()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        Assert.Equal(0, SchemaResetCommand.Run(force: true, repoRoot: _root));
        Assert.False(File.Exists(MigrationFiles.PathFor(_root, "pg", "M20260101000000_init")));
        Assert.False(File.Exists(SnapshotFile.Path(_root)));
    }

    [Fact]
    public void A_routine_edit_fails_check_until_add_drafts_it_alone_into_the_next_migration()
    {
        var release = ReleaseTheBaseline();
        EditStartJobStep("AS $$", "AS $$\n-- edited");

        Assert.Equal(1, Check(release));
        Assert.Equal(0, SchemaAddCommand.Run(name: "edit_start_step", repoRoot: _root, now: Second));

        var pg = File.ReadAllText(MigrationFiles.PathFor(_root, "pg", "M20260102000000_edit_start_step"));
        Assert.Contains("CREATE OR REPLACE FUNCTION {{schema}}.start_job_step(", pg, StringComparison.Ordinal);
        Assert.Contains("-- edited", pg, StringComparison.Ordinal);
        Assert.Contains("VALUES ('M20260102000000_edit_start_step', {{content_hash}})", pg, StringComparison.Ordinal);
        Assert.DoesNotContain("claim_jobs", pg, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "PROCEDURE",
            File.ReadAllText(MigrationFiles.PathFor(_root, "mssql", "M20260102000000_edit_start_step")),
            StringComparison.Ordinal
        );
        Assert.Equal(0, Check(release));
    }

    [Fact]
    public void Check_passes_after_add_then_flags_a_snapshot_edited_by_hand()
    {
        var release = ReleaseTheBaseline();
        Assert.Equal(0, Check(release));

        var path = SnapshotFile.Path(_root);
        var snapshot = SchemaSnapshot.Load(path);
        SchemaSnapshot.Save(snapshot with { Entities = snapshot.Entities.Take(1).ToList() }, path);

        Assert.Equal(1, Check(release));
    }

    [Fact]
    public void Check_fails_while_the_released_file_is_missing_or_was_deleted()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        Assert.Equal(1, Check(NoRelease));

        var release = ReleaseTheBaseline();
        Assert.Equal(0, Check(release));
        File.Delete(ReleasedContract.PathIn(_root));

        Assert.Equal(1, Check(release));
    }

    [Fact]
    public void Add_refuses_a_released_routine_whose_parameters_changed_and_writes_nothing()
    {
        ReleaseTheBaseline();
        var snapshot = File.ReadAllText(SnapshotFile.Path(_root));
        ChangeTheParametersOfStartJobStep();

        Assert.Equal(1, SchemaAddCommand.Run(name: "change_start_step", repoRoot: _root, now: Second));

        Assert.Equal(["M20260101000000_init"], MigrationFiles.Stems(_root, "pg"));
        Assert.Equal(snapshot, File.ReadAllText(SnapshotFile.Path(_root)));
    }

    [Fact]
    public void A_released_file_rewritten_together_with_the_break_is_caught_by_the_release_tag()
    {
        var release = ReleaseTheBaseline();
        ChangeTheParametersOfStartJobStep();
        File.WriteAllText(ReleasedContract.PathIn(_root), Shipping().ToJson());
        Assert.Equal(0, SchemaAddCommand.Run(name: "change_start_step", repoRoot: _root, now: Second));

        // The file now vouches for the change, so only the tag, which a branch cannot rewrite, still holds the release.
        Assert.Empty(ReleaseGuard.Violations(_root, Shipping(), NoRelease));
        Assert.Equal(
            ["pg start_job_step: the released routine's parameters or result changed. Another shape ships under a new name beside it."],
            ReleaseGuard.Violations(_root, Shipping(), release)
        );
        Assert.Equal(1, Check(release));
        Assert.Equal(1, SchemaReleaseCommand.Run(_root, release));
    }

    [Fact]
    public void A_released_migration_taken_out_of_the_file_and_the_tree_is_caught_by_the_release_tag()
    {
        var release = ReleaseTheBaseline();
        var committed = ReleaseGuard.Committed(_root)!;
        File.Delete(MigrationFiles.PathFor(_root, "sqlite", "M20260101000000_init"));
        File.WriteAllText(
            ReleasedContract.PathIn(_root),
            (committed with { Migrations = committed.Migrations.Where(m => m.Key != "sqlite").ToDictionary() }).ToJson()
        );

        Assert.Empty(ReleaseGuard.Violations(_root, Shipping(), NoRelease));
        Assert.Equal(["sqlite: the released migration M20260101000000_init is gone."], ReleaseGuard.Violations(_root, Shipping(), release));
    }

    [Fact]
    public void No_forced_command_replaces_what_a_release_shipped()
    {
        ReleaseTheBaseline();
        var init = MigrationFiles.PathFor(_root, "pg", "M20260101000000_init");
        var released = File.ReadAllText(ReleasedContract.PathIn(_root));

        Assert.Equal(2, SchemaAddCommand.Run(name: "init", repoRoot: _root, now: Second, force: true));
        Assert.Equal(2, SchemaResetCommand.Run(force: true, repoRoot: _root));
        Assert.True(File.Exists(init));

        // A release over a tree that dropped a routine is refused, and the file stays as it was.
        File.Delete(StartJobStepSource);
        Assert.Equal(1, SchemaReleaseCommand.Run(_root, NoRelease));
        Assert.Equal(released, File.ReadAllText(ReleasedContract.PathIn(_root)));
    }

    [Fact]
    public void A_routine_file_that_creates_a_routine_under_another_name_stops_the_capture()
    {
        ReleaseTheBaseline();
        File.Move(StartJobStepSource, StartJobStepSource.Replace("StartJobStep.routine", "BeginJobStep.routine", StringComparison.Ordinal));

        // Read by file name alone, the routine would look removed and added, and the draft would ask for its drop.
        Assert.Throws<InvalidOperationException>(() => Shipping());
    }

    [Fact]
    public void An_addition_passes_check_and_a_release_asks_for_it_in_the_released_file()
    {
        var release = ReleaseTheBaseline();
        var added = Path.Combine(_root, "src", "Acta", "Operations", "Execution", "StartJobStep", "StartJobStepAgain.routine.pg.sql");
        File.WriteAllText(
            added,
            File.ReadAllText(StartJobStepSource).Replace("start_job_step(", "start_job_step_again(", StringComparison.Ordinal)
        );
        Assert.Equal(0, SchemaAddCommand.Run(name: "add_start_step_again", repoRoot: _root, now: Second));

        Assert.Equal(0, Check(release));
        Assert.Equal(1, Check(release, complete: true));
        Assert.Equal(1, Check(release with { Complete = true }));

        Assert.Equal(0, SchemaReleaseCommand.Run(_root, release));
        Assert.Equal(0, Check(release, complete: true));
    }

    [Fact]
    public void A_line_left_for_the_author_in_a_migration_no_release_holds_is_named()
    {
        var release = ReleaseTheBaseline();
        EditStartJobStep("AS $$", "AS $$\n-- edited");
        SchemaAddCommand.Run(name: "edit_start_step", repoRoot: _root, now: Second);
        Assert.Empty(ReleaseGuard.Violations(_root, Shipping(), release));

        File.AppendAllText(MigrationFiles.PathFor(_root, "pg", "M20260102000000_edit_start_step"), "\n-- TODO: backfill the new column.\n");
        File.AppendAllText(MigrationFiles.PathFor(_root, "mssql", "M20260102000000_edit_start_step"), "\n-- WARNING: a column is gone.\n");
        // A released file that already lists the migration does not vouch for it: the release tag does not hold it.
        File.WriteAllText(ReleasedContract.PathIn(_root), Shipping().ToJson());

        Assert.Equal(
            [
                "mssql M20260102000000_edit_start_step: a WARNING or TODO line is left. Write what it asks for, then delete the line.",
                "pg M20260102000000_edit_start_step: a WARNING or TODO line is left. Write what it asks for, then delete the line.",
            ],
            ReleaseGuard.Violations(_root, Shipping(), release).Order()
        );
    }

    private string StartJobStepSource =>
        Path.Combine(_root, "src", "Acta", "Operations", "Execution", "StartJobStep", "StartJobStep.routine.pg.sql");

    private int Check(ReleaseBaseline baseline, bool complete = false) => CheckCommand.Run(_root, baseline, complete);

    /// <summary>What the throwaway tree ships now, as the commands capture it.</summary>
    private ReleasedContract Shipping() => ReleasedContract.Capture(SchemaModel.Discover(), MigrationObjects.All(_root), _root);

    /// <summary>Cuts the baseline and records it as released, and answers the release tag a first release leaves behind.</summary>
    private ReleaseBaseline ReleaseTheBaseline()
    {
        SchemaAddCommand.Run(name: null, repoRoot: _root, now: First);
        Assert.Equal(0, SchemaReleaseCommand.Run(_root, NoRelease));
        return new ReleaseBaseline("v1.0.0", ReleaseGuard.Committed(_root)!, Complete: false);
    }

    private void ChangeTheParametersOfStartJobStep() =>
        EditStartJobStep("p_at_most_once BOOLEAN", "p_at_most_once BOOLEAN,\n    p_note VARCHAR");

    private void EditStartJobStep(string from, string to) =>
        File.WriteAllText(StartJobStepSource, File.ReadAllText(StartJobStepSource).Replace(from, to, StringComparison.Ordinal));
}
