using Acta.Tests.Conformance.Postgres.Testing;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Outbox;

/// <summary>
/// The single mixed-provider case: a SQLite external-outbox source relayed into a PostgreSQL ledger,
/// proving the source and target provider registrations are fully independent - a worker relays a source
/// database on a different provider than its own ledger. Drives the real relay composition
/// (<see cref="OutboxRelay"/> over the SQLite source store and the owned Postgres target). Concrete
/// (not a generic candidate spec), so it binds no per-provider head and adds no matrix.
/// </summary>
[Deploys("echo")]
public sealed class PgSqliteMixedRelaySpec : ActaRuntimeTestBase<PgConformanceFixture, JobsOf<PgSqliteMixedRelaySpec>>
{
    private string _sqlitePath = null!;
    private string _sqliteConn = null!;

    protected override async ValueTask AfterInitializeAsync()
    {
        await base.AfterInitializeAsync();
        _sqlitePath = Path.Combine(Path.GetTempPath(), $"acta-mixed-{Guid.NewGuid():N}.db");
        _sqliteConn = new SqliteConnectionStringBuilder { DataSource = _sqlitePath }.ConnectionString;
        await CreateCanonicalSqliteOutboxAsync();
    }

    protected override ValueTask BeforeDisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(_sqlitePath);
        }
        catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    [Fact(DisplayName = "A SQLite outbox source relays into a Postgres ledger, delivering once and deleting the source row")]
    public async Task Sqlite_source_relays_into_a_postgres_ledger()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Runtime.RegisteredNamespaceIds[TestNamespace];
        var idempotencyKey = Unique("mixed");
        await SeedSqliteRowAsync(Guid.NewGuid(), idempotencyKey);

        // Source store on SQLite, target on the Postgres ledger: two independent provider registrations.
        var store = OutboxOperations.OpenSource(
            new OutboxSourceFactory(_sqliteConn, new Acta.Sqlite.SqliteOutboxDialect(), "main").Create("main", "acta_outbox")
        );
        var target = Services.GetRequiredService<JobsOperations>();
        var relay = new OutboxRelay(store, target);
        var maxInline = Services.GetRequiredService<IOptions<JobsOptions>>().Value.Advanced.MaxInlinePayloadBytes;

        await relay.RunTickAsync(new OutboxRelayTickOptions("sqlite-src", 5, 180, maxInline), ct);

        // The SQLite source row is gone (delivered and finalized) and the Postgres ledger has exactly one job.
        Assert.Equal(0, await CountSqliteRowsAsync());
        Assert.Equal(1, await PgConformanceFixture.CountLedgerJobsByIdempotencyKeyAsync(ns, idempotencyKey));
    }

    // Single-source the canonical table from the tested SQLite DDL API rather than duplicating the text.
    private async Task CreateCanonicalSqliteOutboxAsync()
    {
        await using var c = new SqliteConnection(_sqliteConn);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = Acta.Sqlite.SqliteMigrations.CreateOutboxScript("acta_outbox");
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task SeedSqliteRowAsync(Guid jobRef, string idempotencyKey)
    {
        var payload = Services
            .GetRequiredService<IJobPayloadSerializerRegistry>()
            .Resolve(JobPayloadFormat.Json.Id)
            .Serialize(new TestJobs.Echo("mixed"));
        await using var c = new SqliteConnection(_sqliteConn);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO main.acta_outbox
                (job_ref, namespace_name, job_name, input_format_id, input, idempotency_key,
                 created_at_utc, next_attempt_at_utc, outbox_status_code, failure_count)
            VALUES (@id, @ns, 'echo', 1, @data, @idempotency_key,
                    strftime('%Y-%m-%d %H:%M:%f','now','-5 minutes'),
                    strftime('%Y-%m-%d %H:%M:%f','now','-5 minutes'), 10, 0);
            """;
        // Raw Guid so Microsoft.Data.Sqlite stores the true UPPER-CASE TEXT id an EF producer would write.
        cmd.Parameters.AddWithValue("@id", jobRef);
        cmd.Parameters.AddWithValue("@ns", TestNamespace);
        cmd.Parameters.AddWithValue("@data", payload.Data.ToArray());
        cmd.Parameters.AddWithValue("@idempotency_key", idempotencyKey);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<int> CountSqliteRowsAsync()
    {
        await using var c = new SqliteConnection(_sqliteConn);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM main.acta_outbox;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
