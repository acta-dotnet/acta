using Acta.Tests.Conformance.Testing;
using Npgsql;
using Xunit;

namespace Acta.Tests.Conformance.Postgres.Features.Locks;

/// <summary>
/// The lock's fencing count is drawn with nextval from locks_fence_seq. The suite connects as an owner, so nothing else
/// here would notice a runtime login with table privileges only losing the draw, and acquires on one pooled connection
/// would not notice a sequence that hands each session a block of numbers of its own.
/// </summary>
public sealed class PgLockFenceSequenceSpec : IntegrationSpec<ConformanceFixture>
{
    [Fact(DisplayName = "Any role may draw the fencing count, so a lock needs only table privileges")]
    public async Task Public_may_draw_the_fencing_count()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(Schema.ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT has_sequence_privilege('public', '{Schema.SchemaName}.locks_fence_seq', 'USAGE');";

        Assert.Equal(true, await command.ExecuteScalarAsync(ct));
    }

    [Fact(DisplayName = "Two sessions drawing the fencing count in turn get ascending numbers")]
    public async Task Two_sessions_drawing_in_turn_get_ascending_numbers()
    {
        Assert.SkipWhen(
            IntegrationConfig.PostgresServer == PgServer.YugabyteDb,
            "YugabyteDB gives each connection a block of a sequence's numbers, so the acquire counts in a row there."
        );
        var ct = TestContext.Current.CancellationToken;
        await using var one = new NpgsqlConnection(Schema.ConnectionString);
        await using var other = new NpgsqlConnection(Schema.ConnectionString);
        await one.OpenAsync(ct);
        await other.OpenAsync(ct);

        var first = await DrawAsync(one, ct);
        var second = await DrawAsync(other, ct);
        var third = await DrawAsync(one, ct);

        Assert.True(first < second && second < third, $"Drawn in turn: {first}, {second}, {third}.");
    }

    private async Task<long> DrawAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT nextval('{Schema.SchemaName}.locks_fence_seq');";
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }
}
