using System.Globalization;
using Acta.Tests.Conformance.Testing;
using Microsoft.Data.Sqlite;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Sqlite.Features.Schema;

/// <summary>
/// A later release adds a policy the way the baseline holds one: a base column, its override, and the generated column
/// that picks between them. SQLite adds a generated column to an existing table only as VIRTUAL, so this is what keeps
/// such a migration possible on a ledger that already holds work.
/// </summary>
[Deploys("add-numbers")]
public sealed class AddedOverrideSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<AddedOverrideSpec>>
{
    protected override bool OwnLedger => true;

    [Fact(
        DisplayName = "A later migration adds an override and its effective column to a SQLite ledger that holds work, and its jobs still run"
    )]
    public async Task A_migration_adds_an_override_to_a_ledger_with_work()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(await Jobs.EnqueueAsync(AddNumbers(), ct), ct));
        var waiting = await Jobs.EnqueueAsync(AddNumbers(), ct);

        await Db.ExecuteRawAsync("ALTER TABLE {schema}.definitions ADD COLUMN probe integer NOT NULL DEFAULT 7", ct);
        await Db.ExecuteRawAsync("ALTER TABLE {schema}.definitions ADD COLUMN probe_override integer NULL", ct);
        var stored = await Assert.ThrowsAsync<SqliteException>(() =>
            Db.ExecuteRawAsync($"ALTER TABLE {{schema}}.definitions ADD COLUMN probe_effective integer AS ({Effective}) STORED", ct)
        );
        Assert.Contains("cannot add a STORED column", stored.Message, StringComparison.Ordinal);
        await Db.ExecuteRawAsync($"ALTER TABLE {{schema}}.definitions ADD COLUMN probe_effective integer AS ({Effective}) VIRTUAL", ct);

        Assert.Equal(7, await EffectiveAsync(ct));
        await Db.ExecuteRawAsync("UPDATE {schema}.definitions SET probe_override = 9 WHERE definition_name = 'add-numbers'", ct);
        Assert.Equal(9, await EffectiveAsync(ct));

        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(waiting, ct));
        Assert.Equal(RunOnceStatus.Completed, await Runtime.RunOnceAsync(await Jobs.EnqueueAsync(AddNumbers(), ct), ct));
    }

    private const string Effective = "COALESCE(probe_override, probe)";

    private EnqueueJobRequest AddNumbers() => new(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(1, 2)));

    private async Task<long> EffectiveAsync(CancellationToken ct)
    {
        await using var conn = new SqliteConnection(Schema.ConnectionString);
        await conn.OpenAsync(ct);
        await using var command = conn.CreateCommand();
        command.CommandText = $"SELECT probe_effective FROM {Db.Qualify("definitions")} WHERE definition_name = 'add-numbers'";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
}
