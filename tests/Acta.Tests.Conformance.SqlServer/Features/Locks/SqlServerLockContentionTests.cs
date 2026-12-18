using System.Data;
using Acta.Tests.Conformance.Schema;
using Acta.Tests.Conformance.Sql;
using Acta.Tests.Conformance.SqlServer.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Acta.Tests.Conformance.SqlServer.Features.Locks;

[Collection(SchemaDdlAlone.Name)]
public sealed class SqlServerLockContentionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_key_contenders_reach_insert_without_range_locks_and_settle_the_race(bool sameKey)
    {
        var ct = TestContext.Current.CancellationToken;
        var database = await ActaSharedDatabase.EnsureReadyAsync(new SqlServerConformanceFixture());
        var schema = "acta_lock_probe_" + Guid.NewGuid().ToString("N");
        var gate = schema + ".insert";
        const string readyMessage = "acta-lock-insert-ready";
        await using var admin = new SqlConnection(database.ConnectionString);
        await admin.OpenAsync(ct);
        await TestDdl.RunAsync(() => ExecuteAsync(admin, $"CREATE SCHEMA {schema}", ct));
        try
        {
            await DdlAsync(
                admin,
                $"""
                SELECT TOP (0) job_id, job_status_code, execution_number, leased_by_worker_id
                INTO {schema}.jobs_state FROM {database.SchemaName}.jobs_state;
                SELECT TOP (0) namespace_id, lock_kind_code, lock_key, slot, job_id, expires_at_utc, hold_token, next_start_at_utc
                INTO {schema}.locks FROM {database.SchemaName}.locks;
                ALTER TABLE {schema}.locks ADD PRIMARY KEY (namespace_id, lock_kind_code, lock_key, slot);
                CREATE INDEX ix_expiry ON {schema}.locks (expires_at_utc);
                CREATE SEQUENCE {schema}.locks_fence_seq AS bigint START WITH 1 MINVALUE 1;
                INSERT INTO {schema}.locks VALUES
                    (1, 10, 'a', 0, -1, DATEADD(DAY, 1, SYSUTCDATETIME()), NEWID(), NULL),
                    (1, 10, 'z', 0, -1, DATEADD(DAY, 1, SYSUTCDATETIME()), NEWID(), NULL);
                """,
                ct
            );

            // The batch the worker sends, barrier injected: run as ad-hoc text with bound parameters, as it runs in
            // production, so what contends here is the shipped statement order and nothing a test wrapper added.
            var body = ProviderSqlResources.Read("mssql", "AcquireLock");
            const string insert = "INSERT INTO {{schema}}.locks";
            Assert.Contains(insert, body, StringComparison.Ordinal);
            // Pause the shipped batch after its miss decision. All contenders must reach this point
            // before any INSERT runs. A held gap lock prevents that for distinct keys in the same gap;
            // same-key contenders force the duplicate-key path after the gate opens.
            body = body.Replace(
                    insert,
                    $"""
                    RAISERROR ('{readyMessage}', 10, 1) WITH NOWAIT;
                    DECLARE @gate_result INT;
                    EXEC @gate_result = sys.sp_getapplock
                        @Resource = N'{gate}', @LockMode = 'Shared', @LockOwner = 'Transaction', @LockTimeout = 30000;
                    IF @gate_result < 0 THROW 50000, 'Test insert barrier failed.', 1;
                    {insert}
                    """,
                    StringComparison.Ordinal
                )
                .Replace("{{schema}}", schema, StringComparison.Ordinal);
            await ExecuteAsync(
                admin,
                $"EXEC sys.sp_getapplock @Resource = N'{gate}', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 30000;",
                ct
            );
            const int contenders = 4;
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var arrivals = 0;
            var attempts = Enumerable
                .Range(0, contenders)
                .Select(async index =>
                {
                    await using var connection = new SqlConnection(database.ConnectionString);
                    connection.InfoMessage += (_, args) =>
                    {
                        if (
                            args.Message.Contains(readyMessage, StringComparison.Ordinal)
                            && Interlocked.Increment(ref arrivals) == contenders
                        )
                        {
                            ready.TrySetResult();
                        }
                    };
                    await connection.OpenAsync(ct);
                    await using var command = connection.CreateCommand();
                    command.CommandText = body;
                    command.Parameters.Add(new SqlParameter("@p_namespace_id", SqlDbType.Int) { Value = 1 });
                    command.Parameters.Add(
                        new SqlParameter("@p_lock_key", SqlDbType.NVarChar, 128) { Value = sameKey ? "m.same" : $"m.{index}" }
                    );
                    command.Parameters.Add(new SqlParameter("@p_job_id", SqlDbType.BigInt) { Value = -1L });
                    command.Parameters.Add(new SqlParameter("@p_lease_ttl_seconds", SqlDbType.Int) { Value = 60 });
                    var token = Guid.NewGuid();
                    command.Parameters.Add(new SqlParameter("@p_hold_token", SqlDbType.UniqueIdentifier) { Value = token });
                    command.Parameters.Add(new SqlParameter("@p_execution_number", SqlDbType.BigInt) { Value = DBNull.Value });
                    command.Parameters.Add(new SqlParameter("@p_leased_by_worker_id", SqlDbType.Int) { Value = DBNull.Value });
                    await using var reader = await command.ExecuteReaderAsync(ct);
                    Guid? acquired = null;
                    do
                    {
                        while (await reader.ReadAsync(ct))
                        {
                            Assert.Null(acquired);
                            acquired = reader.GetGuid(0);
                            Assert.Equal(token, acquired.Value);
                        }
                    } while (await reader.NextResultAsync(ct));
                    return acquired;
                })
                .ToArray();
            try
            {
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            }
            finally
            {
                await ExecuteAsync(
                    admin,
                    $"EXEC sys.sp_releaseapplock @Resource = N'{gate}', @LockOwner = 'Session';",
                    CancellationToken.None
                );
                await Task.WhenAll(attempts);
            }

            var acquired = await Task.WhenAll(attempts);
            Assert.Equal(sameKey ? 1 : contenders, acquired.Count(token => token.HasValue));
            await using var inspect = admin.CreateCommand();
            inspect.CommandText = $"SELECT hold_token FROM {schema}.locks WHERE lock_key LIKE 'm.%'";
            await using var rows = await inspect.ExecuteReaderAsync(ct);
            var stored = new List<Guid>();
            while (await rows.ReadAsync(ct))
            {
                stored.Add(rows.GetGuid(0));
            }
            Assert.Equal(acquired.Where(token => token.HasValue).Select(token => token!.Value).Order(), stored.Order());
        }
        finally
        {
            await DdlAsync(
                admin,
                $"""
                DROP TABLE IF EXISTS {schema}.jobs_state; DROP TABLE IF EXISTS {schema}.locks;
                DROP SEQUENCE IF EXISTS {schema}.locks_fence_seq; DROP SCHEMA {schema};
                """,
                CancellationToken.None
            );
        }
    }

    private static Task DdlAsync(SqlConnection connection, string sql, CancellationToken ct) =>
        TestDdl.RunAsync(() => ExecuteAsync(connection, sql, ct));

    private static async Task ExecuteAsync(SqlConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct);
    }
}
