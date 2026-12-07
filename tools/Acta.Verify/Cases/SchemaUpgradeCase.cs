using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.Verify;

/// <summary>
/// Exercises an additive schema upgrade over live baseline data in an isolated trial schema/database: seeds completed,
/// parked (waiting on a signal), and future-scheduled jobs, applies a guarded additive DDL script (nullable column +
/// CHECK constraint + filtered index + self-stamped <c>migrations</c> row with SHA-256 <c>content_hash</c>), tests
/// history-guarded re-apply and direct DDL-guard replay, verifies CHECK enforcement inside rolled-back probe
/// restarts a fresh host under both <c>MigrateOnStartup = true</c> (<c>migrate: true</c>) and read-only preflight
/// (<c>migrate: false</c>, proving rolling-upgrade tolerance of newer migrations) and worker, resumes and cancels
/// pre-upgrade work, runs post-upgrade jobs, and reconciles every durable outcome before <c>certify.sql</c> certifies
/// the ledger.
/// </summary>
public static class SchemaUpgradeCase
{
    public const string MigrationName = "M20990101000000_verify_additive_upgrade";
    public const string ProbeColumn = "upgrade_probe_note";
    public const string ProbeCheck = "ck_jobs_upgrade_probe_note";
    public const string ProbeIndex = "ix_jobs_upgrade_probe_note";

    /// <summary>
    /// Additive migration template for <paramref name="provider"/>, using <c>{{schema}}</c> and <c>{{content_hash}}</c>
    /// tokens: PostgreSQL and SQL Server mirror <c>Acta.Emit -- schema add</c>'s guarded DDL; SQLite uses an inline
    /// <c>CHECK</c> on <c>ALTER TABLE ... ADD COLUMN</c> plus guarded index and history stamp.
    /// </summary>
    public static string TemplateFor(string provider)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        if (Protocol.IsCockroach(provider))
        {
            throw new NotSupportedException(
                $"Provider '{provider}' is skipped by schema-upgrade: CockroachDB DDL requires SERIALIZABLE with schema_locked unlocked."
            );
        }

        return Protocol.Dialect(provider) switch
        {
            "sqlite" => $"""
                ALTER TABLE {SchemaQualifier.Token}.jobs ADD COLUMN {ProbeColumn} text NULL CHECK ({ProbeColumn} IS NULL OR length({ProbeColumn}) > 0);
                CREATE INDEX IF NOT EXISTS {SchemaQualifier.Token}.{ProbeIndex} ON {SchemaQualifier.Token}_jobs ({ProbeColumn}) WHERE {ProbeColumn} IS NOT NULL;
                INSERT INTO {SchemaQualifier.Token}.migrations (name, content_hash)
                VALUES ('{MigrationName}', {SchemaMigration.ContentHashToken})
                ON CONFLICT (name) DO NOTHING;
                """,
            "mssql" => $"""
                SET QUOTED_IDENTIFIER ON;
                SET ANSI_NULLS ON;
                GO
                IF COL_LENGTH(N'{SchemaQualifier.Token}.jobs', N'{ProbeColumn}') IS NULL
                    ALTER TABLE {SchemaQualifier.Token}.jobs ADD {ProbeColumn} varchar(64) NULL;
                GO
                IF OBJECT_ID(N'{SchemaQualifier.Token}.{ProbeCheck}', N'C') IS NULL
                    ALTER TABLE {SchemaQualifier.Token}.jobs ADD CONSTRAINT {ProbeCheck} CHECK ({ProbeColumn} IS NULL OR LEN({ProbeColumn}) > 0);
                GO
                IF INDEXPROPERTY(OBJECT_ID(N'{SchemaQualifier.Token}.jobs'), N'{ProbeIndex}', 'IndexID') IS NULL
                    CREATE INDEX {ProbeIndex} ON {SchemaQualifier.Token}.jobs ({ProbeColumn}) WHERE {ProbeColumn} IS NOT NULL;
                GO
                IF NOT EXISTS (SELECT 1 FROM {SchemaQualifier.Token}.migrations WHERE name = '{MigrationName}')
                INSERT INTO {SchemaQualifier.Token}.migrations (name, content_hash)
                VALUES ('{MigrationName}', {SchemaMigration.ContentHashToken});
                GO
                """,
            "pg" => $"""
                ALTER TABLE {SchemaQualifier.Token}.jobs ADD COLUMN IF NOT EXISTS {ProbeColumn} varchar(64) NULL;
                DO $guard$
                BEGIN
                    IF NOT EXISTS (
                        SELECT 1
                        FROM pg_constraint c
                        INNER JOIN pg_class t ON t.oid = c.conrelid
                        INNER JOIN pg_namespace n ON n.oid = t.relnamespace
                        WHERE n.nspname = '{SchemaQualifier.Token}' AND t.relname = 'jobs' AND c.conname = '{ProbeCheck}'
                    ) THEN
                        ALTER TABLE {SchemaQualifier.Token}.jobs ADD CONSTRAINT {ProbeCheck} CHECK ({ProbeColumn} IS NULL OR length({ProbeColumn}) > 0);
                    END IF;
                END
                $guard$;
                CREATE INDEX IF NOT EXISTS {ProbeIndex} ON {SchemaQualifier.Token}.jobs ({ProbeColumn}) WHERE {ProbeColumn} IS NOT NULL;
                INSERT INTO {SchemaQualifier.Token}.migrations (name, content_hash)
                VALUES ('{MigrationName}', {SchemaMigration.ContentHashToken})
                ON CONFLICT (name) DO NOTHING;
                """,
            var other => throw new ArgumentOutOfRangeException(nameof(provider), provider, $"Unsupported dialect '{other}'."),
        };
    }

    /// <summary>
    /// Statements re-executed directly after the first apply to verify DDL existence guards. PostgreSQL and SQL Server
    /// guard every statement; SQLite lacks <c>ADD COLUMN IF NOT EXISTS</c>, so SQLite re-executes the guarded index and
    /// migration stamp directly while runner history prevents re-running <c>ALTER TABLE ADD COLUMN</c>.
    /// </summary>
    public static string GuardReplayTemplateFor(string provider) =>
        Protocol.Dialect(provider) == "sqlite"
            ? $"""
                CREATE INDEX IF NOT EXISTS {SchemaQualifier.Token}.{ProbeIndex} ON {SchemaQualifier.Token}_jobs ({ProbeColumn}) WHERE {ProbeColumn} IS NOT NULL;
                INSERT INTO {SchemaQualifier.Token}.migrations (name, content_hash)
                VALUES ('{MigrationName}', {SchemaMigration.ContentHashToken})
                ON CONFLICT (name) DO NOTHING;
                """
            : TemplateFor(provider);

    /// <summary>The SHA-256 <c>content_hash</c> recorded in <c>migrations</c> for <paramref name="provider"/>'s template.</summary>
    public static string ContentHashFor(string provider) => new SchemaMigration(MigrationName, TemplateFor(provider)).ContentHash;

    /// <summary>Renders <paramref name="template"/> for <paramref name="provider"/> and <paramref name="schema"/> into executable batches.</summary>
    public static string[] RenderBatches(string provider, string schema, string template, string contentHash)
    {
        var rendered = SchemaQualifier
            .Render(template, Protocol.Dialect(provider), schema)
            .Replace(SchemaMigration.ContentHashToken, $"'{contentHash}'", StringComparison.Ordinal);
        return [.. SchemaMigrations.SplitOnGo(rendered)];
    }

    internal static async Task<CaseResult> RunAsync(
        RunPlan plan,
        Scenario scenario,
        OwnedProvider environment,
        EvidenceBundle bundle,
        CancellationToken ct,
        int repetition = 1
    )
    {
        var tag = $"{environment.Provider}-{scenario.Id}-{repetition}";
        var state = environment.Trial(bundle.Resolve($"repro/state/{tag}"));

        var preDone = new WorkInput("pre-done", Steps: 2);
        var preParked = new WorkInput("pre-parked", Steps: 1, Signal: "resume-after-upgrade");
        var preScheduled = new WorkInput("pre-scheduled");
        var scheduledRunAt = DateTime.UtcNow.AddDays(1);
        WorkInput[] postInputs = [new("post-done-0"), new("post-done-1"), new("post-steps", Steps: 2)];

        long preDoneId;
        JobHandle preParkedHandle;
        JobHandle preScheduledHandle;
        bool stoppedCleanly;
        List<Check> checks = [];

        // Phase 1: provision the V1 baseline, run live jobs to steady states (completed, parked, future-scheduled), and stop the worker.
        using (var beforeHost = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct))
        {
            var jobs = beforeHost.Services.GetRequiredService<IJobs>();
            using var beforeWorker = OwnedWorker.Start(state);
            await beforeWorker.ReadyAsync(ct);

            var preDoneHandle = await jobs.EnqueueAsync(RequestFor(preDone), ct);
            preDoneId = preDoneHandle.JobId;
            preParkedHandle = await jobs.EnqueueAsync(RequestFor(preParked), ct);
            preScheduledHandle = await jobs.EnqueueAsync(RequestFor(preScheduled, scheduledRunAt), ct);

            await FaultCaseRunner.WaitAsync(
                async () =>
                    (await jobs.GetAsync(preDoneHandle, ct))?.Status == JobStatusCode.Succeeded
                    && (await jobs.GetAsync(preParkedHandle, ct))?.Status == JobStatusCode.Suspended,
                plan.Deadline(3, 0, state.DrainRate),
                ct
            );

            stoppedCleanly = await beforeWorker.StopAsync(ct);
        }

        checks.Add(
            new(
                "pre-upgrade-worker-stop",
                state.Provider,
                stoppedCleanly,
                "Pre-upgrade worker drained and exited cleanly before migration."
            )
        );

        // Phase 2: apply the additive delta migration, verify runner + DDL-guard idempotency, migrations content_hash, and CHECK enforcement.
        var expectedHash = ContentHashFor(state.Provider);
        var appliedFirst = await ApplyAdditiveMigrationAsync(state, expectedHash, ct);
        var appliedSecond = await ApplyAdditiveMigrationAsync(state, expectedHash, ct);
        await ReplayGuardedStatementsAsync(state, expectedHash, ct);
        var history = await ReadMigrationsAsync(state, ct);
        var (rejectsEmpty, acceptsValid) = await ProbeConstraintAsync(state, preDoneId, ct);

        var baseline = history.FirstOrDefault(m => m.Name.EndsWith("_init", StringComparison.Ordinal));
        var upgraded = history.SingleOrDefault(m => m.Name == MigrationName);

        checks.Add(
            new("upgrade-applied-once", MigrationName, appliedFirst && !appliedSecond, $"first={appliedFirst} second={appliedSecond}")
        );
        checks.Add(
            new(
                "baseline-history-intact",
                baseline?.Name ?? "missing",
                baseline is { ContentHash.Length: 64 },
                $"Baseline migration retained with 64-char SHA-256 content_hash (rows={history.Count})."
            )
        );
        checks.Add(
            new(
                "upgrade-content-hash",
                MigrationName,
                upgraded is not null && string.Equals(upgraded.ContentHash, expectedHash, StringComparison.Ordinal),
                $"Recorded content_hash matches template SHA-256 ({upgraded?.ContentHash ?? "missing"})."
            )
        );
        checks.Add(
            new(
                "upgrade-check-constraint",
                ProbeCheck,
                rejectsEmpty && acceptsValid,
                $"CHECK rejected empty string ({rejectsEmpty}) and accepted valid text ({acceptsValid}) inside rolled-back probe transactions."
            )
        );

        // Phase 3a: prove an older V1 host starting with MigrateOnStartup = true (migrate: true) cleanly tolerates
        // the newer V1.1 migration without applying, failing, or altering recorded migration history.
        bool migrateStartupTolerated;
        string migrateStartupDetail;
        try
        {
            using var migrateHost = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, true, ct);
            var afterMigrateHistory = await ReadMigrationsAsync(state, ct);
            var historyUnchanged = afterMigrateHistory.Count == history.Count && afterMigrateHistory.SequenceEqual(history);
            migrateStartupTolerated = historyUnchanged;
            migrateStartupDetail = historyUnchanged
                ? $"Older V1 host with MigrateOnStartup = true started cleanly and left {afterMigrateHistory.Count} migration rows intact."
                : $"Migration history changed after MigrateOnStartup = true (before={history.Count}, after={afterMigrateHistory.Count}).";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            migrateStartupTolerated = false;
            migrateStartupDetail = $"{ex.GetType().Name}: {ex.Message}";
        }

        checks.Add(new("older-host-migrate-on-startup", MigrationName, migrateStartupTolerated, migrateStartupDetail));

        // Phase 3b: boot a fresh host under read-only preflight (migrate: false) + worker, verify pre-upgrade state, and run post-upgrade work.
        using (var afterHost = await RuntimeHost.StartAsync(state.Provider, state.ConnectionString, state.Schema, false, false, ct))
        {
            var jobs = afterHost.Services.GetRequiredService<IJobs>();
            using var afterWorker = OwnedWorker.Start(state);
            await afterWorker.ReadyAsync(ct);

            var scheduledBeforeCancel = await jobs.GetAsync(preScheduledHandle, ct);
            var scheduledPreserved =
                scheduledBeforeCancel is { Status: JobStatusCode.Ready, NextRunAtUtc: not null }
                && Math.Abs((scheduledBeforeCancel.NextRunAtUtc.Value - scheduledRunAt).TotalSeconds) < 5;
            checks.Add(
                new(
                    "scheduled-job-preserved",
                    preScheduled.Key,
                    scheduledPreserved,
                    $"Pre-upgrade scheduled job remained Ready with its NextRunAtUtc after migration (status={scheduledBeforeCancel?.Status})."
                )
            );

            var cancelled = await jobs.CancelAsync(preScheduledHandle, "Cancelled after verifying schema upgrade preservation.", ct: ct);
            checks.Add(
                new(
                    "scheduled-job-cancelled",
                    preScheduled.Key,
                    cancelled.Action == ControlAction.Applied && cancelled.Status == JobStatusCode.Cancelled,
                    $"Operator cancel on pre-upgrade scheduled job answered action={cancelled.Action} status={cancelled.Status}."
                )
            );

            await jobs.RaiseSignalAsync(preParkedHandle, "resume-after-upgrade", default(JobPayload), ct: ct);

            var postIds = new List<long>(postInputs.Length + 1) { preParkedHandle.JobId };
            foreach (var post in postInputs)
            {
                postIds.Add((await jobs.EnqueueAsync(RequestFor(post), ct)).JobId);
            }

            var reader = new DurableReader(state);
            await plan.DrainAsync(
                async () => (await reader.ReadAsync(postIds, ct)).Count(r => r.Status != 100),
                plan.Deadline(postIds.Count, 0, state.DrainRate),
                ct
            );

            await afterWorker.StopAsync(ct);
        }

        // Phase 4: reconcile every durable outcome independently against WorkloadModel before certify.sql runs.
        ExpectedOutcome[] expected =
        [
            .. WorkloadModel.Expected([preDone, preParked, .. postInputs]),
            new(preScheduled.Key, "Cancelled", null, JobNamespace: "verify"),
        ];
        var actual = await new DurableReader(state).OutcomesAsync(ct);
        checks.AddRange(OutcomeCheck.Reconcile(expected, actual));

        var checksPath = $"histories/{tag}-checks.json";
        bundle.Write(checksPath, checks.ToArray(), VerifyJson.Default.CheckArray);
        var passed = checks.All(c => c.Passed);
        return new(
            scenario.Id,
            environment.Provider,
            "verify",
            repetition,
            passed ? "PASS" : "FAIL",
            passed ? null : "Additive schema upgrade verification failed.",
            passed ? "PASS" : "FAIL",
            passed ? "PASS" : "UNVERIFIED",
            "COMPLETE",
            "NOT_MEASURED",
            [],
            [checksPath, .. bundle.WriteRows(tag, passed, expected, actual)]
        );
    }

    private static EnqueueJobRequest RequestFor(WorkInput input, DateTime? nextRunAtUtc = null) =>
        new("verify", "work", JobPayload.Json(input, WorkJson.Default.WorkInput), IdempotencyKey: input.Key, NextRunAtUtc: nextRunAtUtc);

    private static async Task<bool> ApplyAdditiveMigrationAsync(OwnedProvider state, string contentHash, CancellationToken ct)
    {
        await using var conn = await state.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = $"SELECT COUNT(*) FROM {state.Table("migrations")} WHERE name = '{MigrationName}'";
            if (Convert.ToInt64(await check.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0)
            {
                return false;
            }
        }

        foreach (var batch in RenderBatches(state.Provider, state.LedgerSchema, TemplateFor(state.Provider), contentHash))
        {
            await ExecuteBatchAsync(conn, tx, batch, ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }

    private static async Task ReplayGuardedStatementsAsync(OwnedProvider state, string contentHash, CancellationToken ct)
    {
        await using var conn = await state.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var batch in RenderBatches(state.Provider, state.LedgerSchema, GuardReplayTemplateFor(state.Provider), contentHash))
        {
            await ExecuteBatchAsync(conn, tx, batch, ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task ExecuteBatchAsync(DbConnection conn, DbTransaction tx, string batch, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = batch;
        cmd.CommandTimeout = SchemaMigrations.CommandTimeoutSeconds;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        do
        {
            while (await reader.ReadAsync(ct)) { }
        } while (await reader.NextResultAsync(ct));
    }

    private sealed record MigrationRow(string Name, string? ContentHash);

    private static async Task<List<MigrationRow>> ReadMigrationsAsync(OwnedProvider state, CancellationToken ct)
    {
        await using var conn = await state.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT name, content_hash FROM {state.Table("migrations")} ORDER BY name";
        List<MigrationRow> rows = [];
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1).Trim()));
        }
        return rows;
    }

    private static async Task<(bool RejectsEmpty, bool AcceptsValid)> ProbeConstraintAsync(
        OwnedProvider state,
        long jobId,
        CancellationToken ct
    )
    {
        var rejectsEmpty = false;
        var acceptsValid = false;
        await using var conn = await state.OpenAsync(ct);

        // Uncommitted transaction disposes and rolls back cleanly across PG, MSSQL, and SQLite without mutating trial rows.
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            try
            {
                await using var bad = conn.CreateCommand();
                bad.Transaction = tx;
                bad.CommandText =
                    $"UPDATE {state.Table("jobs")} SET {ProbeColumn} = '' WHERE job_id = {jobId.ToString(CultureInfo.InvariantCulture)}";
                await bad.ExecuteNonQueryAsync(ct);
            }
            catch (DbException)
            {
                rejectsEmpty = true;
            }
        }

        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await using var good = conn.CreateCommand();
            good.Transaction = tx;
            good.CommandText =
                $"UPDATE {state.Table("jobs")} SET {ProbeColumn} = 'v1.1-upgraded' WHERE job_id = {jobId.ToString(CultureInfo.InvariantCulture)}";
            acceptsValid = await good.ExecuteNonQueryAsync(ct) == 1;
        }

        return (rejectsEmpty, acceptsValid);
    }
}
