using System.Globalization;
using Acta.Sqlite;
using Acta.Testing;
using Acta.Tests.Conformance.Sql;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Storage;

/// <summary>
/// Verifies the process-static SQLite persistent writer slot: stale transactions roll back before the next write,
/// pooled read connections keep <c>acta_error</c> off the pool, consecutive claims stay disjoint across reused temp
/// tables, disposed leases reject reopening, and disposing the last session releases the file handle immediately.
/// </summary>
public sealed class SqliteWriteSlotTests
{
    [Fact]
    public async Task Disposing_the_last_session_releases_the_file_handle_for_deletion()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"acta-slot-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;

        try
        {
            await SqliteMigrations.ApplyAsync(cs, "acta", ct);

            await using (var session = NewSession(cs))
            {
                await session.RunInTransactionAsync(
                    async (tx, token) =>
                    {
                        await using var cmd = tx.Connection!.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "SELECT 1;";
                        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
                    },
                    static _ => true,
                    ct
                );
            }

            // Pooled connections opened during migration must be cleared, while the persistent writer was non-pooled
            // and must already be closed by DbSession.DisposeAsync above.
            ClearPool(cs);

            File.Delete(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(cs);
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [Fact]
    public async Task Disposed_session_cannot_reopen_the_persistent_writer()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"acta-slot-disposed-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;

        try
        {
            await SqliteMigrations.ApplyAsync(cs, "acta", ct);

            var dialect = new SqliteDialect();
            var writer = dialect.AcquireOwnedWriteSession(cs)!;
            await writer.DisposeAsync();

            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await writer.EnterWriteAsync(ct));
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => await writer.OpenWriterAsync(ct));
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(cs);
            ClearPool(cs);
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [Fact]
    public async Task A_stale_open_transaction_on_the_persistent_writer_is_rolled_back_before_the_next_write()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"acta-slot-stale-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;

        try
        {
            await SqliteMigrations.ApplyAsync(cs, "acta", ct);

            await using var session = NewSession(cs);

            // Simulate a leaked BEGIN transaction on the persistent writer handle without a managed DbTransaction.
            var dialect = new SqliteDialect();
            var queue = dialect.OwnedWriteQueue(cs);
            using var writer = dialect.AcquireOwnedWriteSession(cs)!;
            await queue.WaitAsync(ct);
            try
            {
                var conn = await writer.OpenWriterAsync(ct);
                await using (var begin = conn.CreateCommand())
                {
                    begin.CommandText = "BEGIN IMMEDIATE;";
                    await begin.ExecuteNonQueryAsync(ct);
                }

                // Re-opening the writer must detect autocommit=0 and roll back the stale transaction cleanly.
                var cleaned = await writer.OpenWriterAsync(ct);
                await using var tx = dialect.BeginOwnedWriteTransaction(cleaned);
                await tx.CommitAsync(ct);
            }
            finally
            {
                queue.Release();
            }
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(cs);
            ClearPool(cs);
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [Fact]
    public async Task Pooled_read_connections_do_not_register_acta_error()
    {
        var ct = TestContext.Current.CancellationToken;
        var dialect = new SqliteDialect();
        await using var conn = dialect.CreateConnection("Data Source=:memory:");
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT acta_error('boom');";
        var ex = await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteScalarAsync(ct));
        Assert.Contains("no such function: acta_error", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Consecutive_claims_on_a_persistent_writer_return_disjoint_job_ids_without_stale_temp_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"acta-slot-claim-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;

        try
        {
            const string ns = "slot-claim-disjoint";
            await using var host = await ActaTestHost.StartAsync(
                (j, _) =>
                {
                    j.UseSqlite(o =>
                    {
                        o.ConnectionString = cs;
                        o.MigrateOnStartup = true;
                    });
                    j.OverrideNamespace<TestJobs.TestJobsManifest>(ns);
                    j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
                },
                new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
                ct
            );

            var expectedIds = new HashSet<long>();
            for (var i = 0; i < 5; i++)
            {
                var job = await host.Jobs.EnqueueAsync(
                    new EnqueueJobRequest(ns, "add-numbers", JobPayload.Json(new TestJobs.AddNumbers(i, i + 1))),
                    ct
                );
                expectedIds.Add(job.JobId);
            }

            var workersOps = host.Services.GetRequiredService<WorkersOperations>();
            var started = await workersOps.StartWorkerAsync(
                StartWorkerCommand.Create(
                    namespaceName: ns,
                    hostName: "test-host",
                    deploymentVersion: "1.0.0",
                    engineVersion: null,
                    dotnetVersion: null,
                    processId: Environment.ProcessId,
                    maxConcurrentExecutors: 4,
                    leaseTtlSeconds: 60,
                    workerRef: Guid.CreateVersion7(),
                    requiresDeployment: false
                ),
                ct
            );
            Assert.NotNull(started);
            Assert.NotNull(started.WorkerId);
            var namespaceId = started.NamespaceId;
            var workerId = started.WorkerId.Value;
            var executionOps = host.Services.GetRequiredService<ExecutionOperations>();

            var first = await executionOps.ClaimJobsAsync(new ClaimOptions(namespaceId, workerId, MaxBatch: 2), 60, ct);
            var second = await executionOps.ClaimJobsAsync(new ClaimOptions(namespaceId, workerId, MaxBatch: 2), 60, ct);
            var third = await executionOps.ClaimJobsAsync(new ClaimOptions(namespaceId, workerId, MaxBatch: 2), 60, ct);
            var empty = await executionOps.ClaimJobsAsync(new ClaimOptions(namespaceId, workerId, MaxBatch: 2), 60, ct);

            Assert.Equal(2, first.Jobs.Count);
            Assert.Equal(2, second.Jobs.Count);
            Assert.Single(third.Jobs);
            Assert.Empty(empty.Jobs);
            Assert.NotNull(empty.Horizon);
            Assert.Null(empty.Horizon.Value.NextReadyAtUtc);

            var claimedIds = first.Jobs.Concat(second.Jobs).Concat(third.Jobs).Select(j => j.JobId).ToList();
            Assert.Equal(5, claimedIds.Count);
            Assert.Equal(expectedIds, claimedIds.ToHashSet());
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(cs);
            ClearPool(cs);
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [Theory]
    [InlineData("shared-memory")]
    [InlineData("uri-memory")]
    [InlineData("uri-file")]
    public async Task Shared_memory_and_uri_connection_strings_support_enqueue_claim_complete_and_miss_fallback(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid().ToString("N");
        string? filePath = null;
        var cs = mode switch
        {
            "shared-memory" => $"Data Source=acta-shared-{id};Mode=Memory;Cache=Shared",
            "uri-memory" => $"Data Source=file:acta-uri-mem-{id}?mode=memory&cache=shared",
            "uri-file" => BuildFileUriConnectionString(id, out filePath),
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };

        // Shared-cache in-memory databases live as long as at least one connection holds them open.
        SqliteConnection? keepAlive = null;
        try
        {
            if (filePath is null)
            {
                keepAlive = new SqliteConnection(cs);
                await keepAlive.OpenAsync(ct);
            }

            const string ns = "slot-uri-test";
            await using var host = await ActaTestHost.StartAsync(
                (j, _) =>
                {
                    j.UseSqlite(o =>
                    {
                        o.ConnectionString = cs;
                        o.MigrateOnStartup = true;
                    });
                    j.OverrideNamespace<TestJobs.TestJobsManifest>(ns);
                    j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
                },
                new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
                ct
            );

            // 1. Enqueue + ACTA_ERROR domain rejection verify the persistent writer has acta_error installed.
            var rejected = await Assert.ThrowsAsync<EnqueueRejectedException>(() =>
                host.Jobs.EnqueueAsync(new EnqueueJobRequest(ns, "does-not-exist", JobPayload.Json(new TestJobs.AddNumbers(1, 2))), ct)
            );
            Assert.Equal(EnqueueRejectionReason.RouteUnknown, rejected.Reason);

            var job = await host.Jobs.EnqueueAsync(
                new EnqueueJobRequest(ns, "add-numbers", JobPayload.Json(new TestJobs.AddNumbers(4, 5))),
                ct
            );

            // 2. ClaimJobs -> handler -> CompleteExecutions plain path.
            Assert.Equal(ActaRunStatus.Succeeded, await host.RunOnceAsync(job, ct));
            Assert.Equal(9, (await host.Jobs.GetResultAsync<TestJobs.AddNumbersResult>(job, ct)).Sum);

            // 3. Re-completing an already-terminal execution via plain CompleteExecutions exercises the
            // same-transaction miss fallback instead of silently dropping the missed row.
            var executionOps = host.Services.GetRequiredService<ExecutionOperations>();
            var repeat = await executionOps.CompleteExecutionsAsync(
                new CompleteExecutionsCommand(
                    WorkerId: 1,
                    [
                        new CompleteExecutionsValues(
                            JobId: job.JobId,
                            ExecutionNumber: 1,
                            Succeeded: true,
                            ResultFormatId: 0,
                            Result: ReadOnlyMemory<byte>.Empty,
                            EventCode: EventCode.JobExecutionSucceeded,
                            Reason: null,
                            EventMessage: null,
                            DurationMs: 1,
                            WaitMs: 1,
                            FailureCount: null,
                            RetentionSeconds: null
                        ),
                    ]
                ),
                ct
            );
            var row = Assert.Single(repeat.Rows);
            Assert.Equal(job.JobId, row.JobId);
            Assert.Equal(CompleteExecutionsAction.AlreadyTerminal, row.Action);
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(cs);
            if (keepAlive is not null)
            {
                await keepAlive.DisposeAsync();
            }
            ClearPool(cs);
            if (filePath is not null)
            {
                TryDelete(filePath);
                TryDelete(filePath + "-wal");
                TryDelete(filePath + "-shm");
            }
        }
    }

    private static string BuildFileUriConnectionString(string id, out string path)
    {
        path = Path.Combine(Path.GetTempPath(), $"acta-slot-uri-{id}.db");
        return $"Data Source=file:{path.Replace('\\', '/')}?mode=rwc";
    }

    [Fact]
    public void DatabaseIdentity_respects_filesystem_case_sensitivity_and_keeps_shared_memory_case_sensitive()
    {
        var dir = Path.GetTempPath();
        var upper = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir, "Acme.db") }.ConnectionString;
        var lower = new SqliteConnectionStringBuilder { DataSource = Path.Combine(dir, "acme.db") }.ConnectionString;

        Assert.NotEqual(
            SqliteWriteSlot.DatabaseIdentityFor(upper, caseInsensitiveFileSystem: false),
            SqliteWriteSlot.DatabaseIdentityFor(lower, caseInsensitiveFileSystem: false)
        );
        Assert.Equal(
            SqliteWriteSlot.DatabaseIdentityFor(upper, caseInsensitiveFileSystem: true),
            SqliteWriteSlot.DatabaseIdentityFor(lower, caseInsensitiveFileSystem: true)
        );

        const string memUpper = "Data Source=Acme;Mode=Memory;Cache=Shared";
        const string memLower = "Data Source=acme;Mode=Memory;Cache=Shared";
        Assert.NotEqual(
            SqliteWriteSlot.DatabaseIdentityFor(memUpper, caseInsensitiveFileSystem: true),
            SqliteWriteSlot.DatabaseIdentityFor(memLower, caseInsensitiveFileSystem: true)
        );
    }

    [Fact]
    public async Task Two_paths_differing_only_by_case_keep_separate_writers_on_case_sensitive_filesystems()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows file paths are case-insensitive.");

        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), $"acta-slot-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var upperPath = Path.Combine(dir, "Acme.db");
        var lowerPath = Path.Combine(dir, "acme.db");
        var upperCs = new SqliteConnectionStringBuilder { DataSource = upperPath }.ConnectionString;
        var lowerCs = new SqliteConnectionStringBuilder { DataSource = lowerPath }.ConnectionString;

        try
        {
            await SqliteMigrations.ApplyAsync(upperCs, "acta", ct);
            await SqliteMigrations.ApplyAsync(lowerCs, "acta", ct);

            await using var upperSession = NewSession(upperCs);
            await using var lowerSession = NewSession(lowerCs);

            await InsertNamespaceAsync(upperSession, "upper-db", ct);
            await InsertNamespaceAsync(lowerSession, "lower-db", ct);

            Assert.Equal(["upper-db"], await ReadNamespacesAsync(upperCs, ct));
            Assert.Equal(["lower-db"], await ReadNamespacesAsync(lowerCs, ct));
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(upperCs);
            SqliteDialect.RemoveWriteQueue(lowerCs);
            ClearPool(upperCs);
            ClearPool(lowerCs);
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Readonly_and_readwrite_sessions_on_the_same_file_do_not_inherit_each_others_writer_options(bool readOnlyFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"acta-slot-mode-{Guid.NewGuid():N}.db");
        var readWriteCs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ConnectionString;
        var readOnlyCs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ConnectionString;

        try
        {
            await SqliteMigrations.ApplyAsync(readWriteCs, "acta", ct);

            var dialect = new SqliteDialect();
            Assert.Same(dialect.OwnedWriteQueue(readWriteCs), dialect.OwnedWriteQueue(readOnlyCs));

            await using var first = NewSession(readOnlyFirst ? readOnlyCs : readWriteCs);
            await using var second = NewSession(readOnlyFirst ? readWriteCs : readOnlyCs);
            var readOnlySession = readOnlyFirst ? first : second;
            var readWriteSession = readOnlyFirst ? second : first;

            if (readOnlyFirst)
            {
                var ex = await Assert.ThrowsAsync<SqliteException>(() => InsertNamespaceAsync(readOnlySession, "blocked", ct));
                Assert.Equal(8, ex.SqliteErrorCode);
                await InsertNamespaceAsync(readWriteSession, "allowed", ct);
            }
            else
            {
                await InsertNamespaceAsync(readWriteSession, "allowed", ct);
                var ex = await Assert.ThrowsAsync<SqliteException>(() => InsertNamespaceAsync(readOnlySession, "blocked", ct));
                Assert.Equal(8, ex.SqliteErrorCode);
            }

            Assert.Equal(["allowed"], await ReadNamespacesAsync(readWriteCs, ct));
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(readWriteCs);
            ClearPool(readWriteCs);
            ClearPool(readOnlyCs);
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [Fact]
    public async Task DataDirectory_macro_and_relative_paths_open_the_same_file_for_writer_and_readers()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), $"acta-datadir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var previousDataDir = AppDomain.CurrentDomain.GetData("DataDirectory");
        var macroCs = "Data Source=|DataDirectory|macro-test.db";
        var relativeCs = "Data Source=relative-test.db";
        var macroPath = Path.Combine(tempDir, "macro-test.db");
        var relativePath = Path.Combine(tempDir, "relative-test.db");

        try
        {
            AppDomain.CurrentDomain.SetData("DataDirectory", tempDir);

            // Writer connection string must preserve caller Data Source so Microsoft.Data.Sqlite resolves DataDirectory identically.
            var (macroSlotKey, macroWriterCs) = SqliteWriteSlot.NormalizeWriterOptions(macroCs, caseInsensitiveFileSystem: true);
            Assert.Contains("|DataDirectory|macro-test.db", macroWriterCs, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(macroPath.ToUpperInvariant(), macroSlotKey, StringComparison.Ordinal);

            await SqliteMigrations.ApplyAsync(macroCs, "acta", ct);
            await using (var session = NewSession(macroCs))
            {
                await InsertNamespaceAsync(session, "ns-macro", ct);
            }
            Assert.Equal(["ns-macro"], await ReadNamespacesAsync(macroCs, ct));
            Assert.True(File.Exists(macroPath));

            await SqliteMigrations.ApplyAsync(relativeCs, "acta", ct);
            await using (var session = NewSession(relativeCs))
            {
                await InsertNamespaceAsync(session, "ns-rel", ct);
            }
            Assert.Equal(["ns-rel"], await ReadNamespacesAsync(relativeCs, ct));
            Assert.True(File.Exists(relativePath));
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(macroCs);
            SqliteDialect.RemoveWriteQueue(relativeCs);
            ClearPool(macroCs);
            ClearPool(relativeCs);
            AppDomain.CurrentDomain.SetData("DataDirectory", previousDataDir);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ContainsTempTableDdl_ignores_comments_and_ExtendWorkerLeases_caches_prepared_command()
    {
        Assert.False(SqliteWriteSlot.ContainsTempTableDdl("-- with no temp tables\nUPDATE t SET a = 1;"));
        Assert.False(SqliteWriteSlot.ContainsTempTableDdl("/* CREATE TEMP TABLE x (a INT) */ SELECT 'TEMP TABLE';"));
        Assert.True(SqliteWriteSlot.ContainsTempTableDdl("CREATE TEMP TABLE _claimed (job_id INT);"));
        Assert.True(SqliteWriteSlot.ContainsTempTableDdl("CREATE TEMPORARY TABLE _claimed (job_id INT);"));

        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"acta-slot-hb-{Guid.NewGuid():N}.db");
        var cs = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;

        try
        {
            const string ns = "slot-hb-cache";
            await using var host = await ActaTestHost.StartAsync(
                (j, _) =>
                {
                    j.UseSqlite(o =>
                    {
                        o.ConnectionString = cs;
                        o.MigrateOnStartup = true;
                    });
                    j.OverrideNamespace<TestJobs.TestJobsManifest>(ns);
                    j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
                },
                new ActaTestHostOptions { ConfigureServices = s => s.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false) },
                ct
            );

            var workersOps = host.Services.GetRequiredService<WorkersOperations>();
            var started = await workersOps.StartWorkerAsync(
                StartWorkerCommand.Create(ns, "host", "1.0.0", null, null, Environment.ProcessId, 4, 60, Guid.CreateVersion7(), false),
                ct
            );
            Assert.NotNull(started);
            var before = SqliteWriteSlot.PreparedCommandCount(cs);
            var hb = new ExtendWorkerLeasesCommand(started.WorkerId!.Value, LeaseTtlSeconds: 60, Draining: false, [], []);
            await workersOps.ExtendWorkerLeasesAsync(hb, ct);
            var afterFirst = SqliteWriteSlot.PreparedCommandCount(cs);
            await workersOps.ExtendWorkerLeasesAsync(hb, ct);
            var afterSecond = SqliteWriteSlot.PreparedCommandCount(cs);

            Assert.Equal(before + 1, afterFirst);
            Assert.Equal(afterFirst, afterSecond);
        }
        finally
        {
            SqliteDialect.RemoveWriteQueue(cs);
            ClearPool(cs);
            TryDelete(path);
            TryDelete(path + "-wal");
            TryDelete(path + "-shm");
        }
    }

    [Fact]
    public void DatabaseIdentityFor_respects_case_sensitivity_flag()
    {
        var lower = SqliteWriteSlot.DatabaseIdentityFor("Data Source=acta.db", caseInsensitiveFileSystem: true);
        var upper = SqliteWriteSlot.DatabaseIdentityFor("Data Source=ACTA.DB", caseInsensitiveFileSystem: true);
        Assert.Equal(lower, upper);

        var sensitiveLower = SqliteWriteSlot.DatabaseIdentityFor("Data Source=acta.db", caseInsensitiveFileSystem: false);
        var sensitiveUpper = SqliteWriteSlot.DatabaseIdentityFor("Data Source=ACTA.DB", caseInsensitiveFileSystem: false);
        Assert.NotEqual(sensitiveLower, sensitiveUpper);
    }

    private static Task InsertNamespaceAsync(DbSession session, string name, CancellationToken ct) =>
        session.RunInTransactionAsync(
            async (tx, token) =>
            {
                await using var cmd = tx.Connection!.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO main.acta_namespaces (namespace_name, owner_team, description, namespace_status_code, version)
                    VALUES (@name, NULL, NULL, 10, 0);
                    """;
                var p = cmd.CreateParameter();
                p.ParameterName = "@name";
                p.Value = name;
                cmd.Parameters.Add(p);
                return await cmd.ExecuteNonQueryAsync(token);
            },
            static _ => true,
            ct
        );

    private static async Task<List<string>> ReadNamespacesAsync(string cs, CancellationToken ct)
    {
        var names = new List<string>();
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT namespace_name FROM main.acta_namespaces WHERE namespace_name <> 'sys' ORDER BY namespace_name;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    private static void ClearPool(string cs)
    {
        using var pool = new SqliteConnection(cs);
        SqliteConnection.ClearPool(pool);
    }

    private static DbSession NewSession(string cs)
    {
        var dialect = new SqliteDialect();
        var options = new SqlProviderOptions { ConnectionString = cs, Schema = "acta" };
        return new DbSession(options, dialect, ProviderSqlResources.Catalog("sqlite", "acta"));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
