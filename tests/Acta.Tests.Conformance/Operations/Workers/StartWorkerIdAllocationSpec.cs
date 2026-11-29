using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Storage;
using Acta.Tests.Conformance.Testing;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Workers;

/// <summary>
/// A development restart - the deploy and the worker start - against a namespace that already exists must allocate no
/// namespace id. PostgreSQL evaluates an identity default before it detects an <c>ON CONFLICT</c>, and SQLite advances
/// <c>sqlite_sequence</c> before it detects one, so an upsert-shaped namespace insert would silently spend one
/// <c>namespaces.namespace_id</c> on every restart - the id space would drain at restart rate rather
/// than at namespace-creation rate.
/// </summary>
/// <remarks>
/// Asserted as density on most providers, so an id handed out with no row is a burned id; on YugabyteDB,
/// whose 100-value session sequence cache drops unused ids on pooled connection resets, the spec also reads
/// the sequence's <c>last_value</c> across the restarts to prove they drew nothing. On servers the class runs
/// on a schema of its own; on SQLite it shares the file where one stray deletion occurs, so the density gate
/// requires fewer holes than restarts.
/// </remarks>
[ConformanceSpec(
    "worker.start.id-allocation",
    "A deploy allocates a namespace id only when it creates the namespace",
    Area = "Workers",
    Contract = "A deploy and a worker start against an existing namespace allocate no namespace id, so the id space tracks namespaces created, not restarts."
)]
public sealed class StartWorkerIdAllocationSpec : ActaStorageTestBase<ConformanceFixture>
{
    // A burning namespace insert opens one hole per restart, so this is both the signal and the margin:
    // eight holes to fail on, against the single stray deletion a full run is known to leave.
    private const int Restarts = 8;

    protected override bool OwnSchema => true;

    [Fact(DisplayName = "Restarting workers against an existing namespace allocates no namespace ids")]
    public async Task Repeated_starts_against_one_namespace_allocate_no_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = Unique("sw-alloc-a");
        var second = Unique("sw-alloc-b");

        var (firstId, _) = await WorkerTestOps.StartAsync(Services, first, "team-a", "desc", "host-0", "v1", null, null, 4000, 4, ct);
        var isYugabyte = Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer == PgServer.YugabyteDb;
        long? sequenceBeforeRestarts = isYugabyte ? await ReadNamespaceSequenceLastValueAsync(ct) : null;

        // Unchanged metadata on purpose: these restarts write no namespace row, which is the case a
        // burning shape charges an id for.
        for (var i = 1; i <= Restarts; i++)
        {
            await WorkerTestOps.StartAsync(Services, first, "team-a", "desc", $"host-{i}", "v1", null, null, 4000 + i, 4, ct);
        }

        if (isYugabyte)
        {
            // YugabyteDB enforces a 100-value session sequence cache, so pooled connection resets drop unused
            // cached values between first and second even when restarts burn zero ids. Checking the sequence
            // directly proves the restarts drew nothing.
            var sequenceAfterRestarts = await ReadNamespaceSequenceLastValueAsync(ct);
            Assert.Equal(sequenceBeforeRestarts, sequenceAfterRestarts);
        }

        var (secondId, _) = await WorkerTestOps.StartAsync(Services, second, "team-a", "desc", "host-last", "v1", null, null, 4100, 4, ct);

        Assert.True(secondId > firstId, $"the second namespace got id {secondId}, at or below the first namespace's {firstId}");

        if (isYugabyte && secondId > sequenceBeforeRestarts)
        {
            return;
        }

        var span = secondId - firstId + 1;
        var occupied = await Db.From<NamespaceEntity>().Where(n => n.Id >= firstId && n.Id <= secondId).CountAsync(ct);
        var holes = span - occupied;
        Assert.True(
            holes < Restarts,
            $"ids {firstId}..{secondId} span {span} values but only {occupied} carry a namespace row: "
                + $"{holes} id(s) were allocated without creating a namespace, which is what {Restarts} "
                + "restarts of an existing namespace must never do"
        );
    }

    private async Task<long> ReadNamespaceSequenceLastValueAsync(CancellationToken ct)
    {
        await using var conn = await Db.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT pg_get_serial_sequence('{Schema.SchemaName}.namespaces', 'namespace_id')";
        var sequenceName = Convert.ToString(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        Assert.False(string.IsNullOrWhiteSpace(sequenceName));
        cmd.CommandText = $"SELECT last_value FROM {sequenceName}";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }
}
