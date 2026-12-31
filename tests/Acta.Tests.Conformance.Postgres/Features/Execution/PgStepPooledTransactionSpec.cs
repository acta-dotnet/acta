using System.Data.Common;
using System.Globalization;
using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Execution;

/// <summary>
/// Npgsql keeps one transaction object for each pooled connection and revives it for that connection's next user. A
/// step whose body disposed its transaction and closed its connection has passed that object on, so the step
/// ends without disposing it: the next user's transaction stays open and commits.
/// </summary>
[Deploys("job-step-transaction")]
public sealed class PgStepPooledTransactionSpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgStepPooledTransactionSpec>>
{
    private const string ProbeTable = "acta_txn_step";

    [Fact(
        DisplayName = "A body that disposes the step's transaction and connection fails the step, and the pool's next user keeps its transaction"
    )]
    public async Task Body_that_gives_its_connection_back_fails_the_step_and_the_pools_next_user_keeps_its_transaction()
    {
        var ct = TestContext.Current.CancellationToken;
        string table;
        await using (var setup = await Db.OpenConnectionAsync(ct))
        {
            table = await Fixture.EnsureBusinessProbeTableAsync(setup, Schema.SchemaName, ProbeTable);
        }

        var run = new StepTransactionRun(table, Unique("marker"), StepTransactionProbes.DisposeBoth);
        var sentinel = Unique("sentinel");
        var enqueued = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-step-transaction", JobPayload.Json(run)), ct);

        // The pool's next user holds the transaction object the body disposed, with a row written, while the step ends.
        DbTransaction? borrowed = null;
        string? transactionId = null;
        StepTransactionProbes.AfterDisposal(enqueued.JobId, async disposed =>
        {
            borrowed = await BorrowAsync(disposed, ct);
            await using var insert = Command(borrowed, $"INSERT INTO {table} (marker) VALUES (@marker)");
            insert.AddParameter("@marker", sentinel, typeof(string), DbProvider.Postgres);
            await insert.ExecuteNonQueryAsync(ct);
            transactionId = await TransactionIdAsync(borrowed, ct);
        });

        Assert.Equal(RunOnceStatus.Failed, await Runtime.RunOnceAsync(enqueued, ct));

        await using (borrowed!.Connection)
        {
            var failed = await ReadLatestEventAsync(enqueued.JobId, EventCode.JobFailed, ct);
            Assert.Contains("committed, rolled back or disposed the step's transaction", failed.EventMessage, StringComparison.Ordinal);
            Assert.Equal(transactionId, await TransactionIdAsync(borrowed, ct));
            await borrowed.CommitAsync(ct);
        }

        Assert.Equal(1, await CountMarkersAsync(table, sentinel, ct));
        Assert.Equal(0, await CountMarkersAsync(table, run.Marker, ct));
    }

    /// <summary>
    /// Opens connections as a step does, from the pool of the application's own connection string, until one
    /// begins the very transaction object <paramref name="disposed"/>: the connection the body gave back.
    /// </summary>
    private async Task<DbTransaction> BorrowAsync(DbTransaction disposed, CancellationToken ct)
    {
        var dialect = Services.GetRequiredService<ISqlDialect>();
        var connectionString = Services.GetRequiredService<SqlProviderOptions>().ConnectionString;
        var borrowed = await SpecWaits.RepeatUntilAsync(
            async () =>
            {
                var connection = dialect.CreateCallerConnection(connectionString);
                await connection.OpenAsync(ct);
                var transaction = await connection.BeginTransactionAsync(ct);
                if (ReferenceEquals(transaction, disposed))
                {
                    return transaction;
                }

                await transaction.DisposeAsync();
                await connection.DisposeAsync();
                return null;
            },
            found => found is not null,
            ct
        );
        return Assert.IsAssignableFrom<DbTransaction>(borrowed);
    }

    /// <summary>The id of the transaction the server has open for <paramref name="transaction"/>'s connection.</summary>
    private static async Task<string?> TransactionIdAsync(DbTransaction transaction, CancellationToken ct)
    {
        // CockroachDB has no such function; there the row the next user wrote before the step ended is the proof.
        var sql = IntegrationConfig.PostgresServer == PgServer.CockroachDb ? "SELECT 'open'" : "SELECT txid_current()::text";
        await using var read = Command(transaction, sql);
        return (string?)await read.ExecuteScalarAsync(ct);
    }

    private async Task<long> CountMarkersAsync(string table, string marker, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var count = connection.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM {table} WHERE marker = @marker";
        count.AddParameter("@marker", marker, typeof(string), DbProvider.Postgres);
        return Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static DbCommand Command(DbTransaction transaction, string sql)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }
}
