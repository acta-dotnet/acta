namespace Acta;

/// <summary>
/// Provider statements that run beside the migrations and that the published provision scripts repeat word for word.
/// Core holds them so a provider and Acta.Emit read one copy, and no provider package references the tool.
/// </summary>
internal static class InstallSql
{
    /// <summary>
    /// The first batch of every SQL Server install, the published script's included: it refuses a system database and
    /// changes no database setting.
    /// </summary>
    internal const string SqlServerGuard = """
        IF DB_NAME() IN (N'master', N'tempdb', N'model', N'msdb')
        BEGIN
            RAISERROR(N'Acta installs into a database of its own, never master, tempdb, model or msdb.', 16, 1);
            SET NOEXEC ON;
        END
        """;

    /// <summary>
    /// One when the SQLite file holds the tables every release candidate before the prefix left unprefixed, by name alone,
    /// and no history under this schema's prefix: a migrations table of that name may be the application's own, so its
    /// columns are never read. The published script refuses on the same probe.
    /// </summary>
    internal const string SqliteEarlierCandidateProbe = """
        SELECT
            (
                SELECT COUNT(*)
                FROM main.sqlite_master
                WHERE type = 'table' AND name IN ('checkpoints', 'jobs', 'migrations', 'namespaces')
            ) = 4
            AND NOT EXISTS (SELECT 1 FROM main.sqlite_master WHERE type = 'table' AND name = '{{schema}}_migrations')
        """;

    /// <summary>
    /// The plan settings of <c>claim_jobs</c> and <c>complete_executions</c>, on native PostgreSQL only
    /// (docs/sql-internals.md, "Locking reads seek").
    /// </summary>
    internal static string PostgresRoutineSettings(string schema)
    {
        SqlIdentifierSyntax.ValidateBareIdentifier(schema, nameof(schema));
        return $$"""
            DO $$
            BEGIN
                IF version() NOT LIKE '%-YB-%' THEN
                    ALTER FUNCTION {{schema}}.claim_jobs SET plan_cache_mode = force_generic_plan SET enable_seqscan = off;
                    ALTER FUNCTION {{schema}}.complete_executions SET plan_cache_mode = force_generic_plan SET enable_seqscan = off;
                END IF;
            END
            $$;
            """;
    }
}
