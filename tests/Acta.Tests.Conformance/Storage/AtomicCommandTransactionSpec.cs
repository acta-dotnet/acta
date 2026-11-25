using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Storage;

[ConformanceSpec(
    "session.atomic-command",
    "Commands keep mutation and audit in one transaction",
    Area = "Storage",
    Contract = "SQL failure rolls back the operation and successful caller-owned writes leave transaction finalization to the caller."
)]
public sealed class AtomicCommandTransactionSpec : ActaStorageTestBase<ConformanceFixture>
{
    private static readonly StoreCommand Command = new("UpdateNamespace");

    private Action<DbCommand> Bind(long version, bool validDetails = true) =>
        cmd =>
        {
            var dialect = Services.GetRequiredService<ISqlDialect>();
            cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Sql.NamespaceName, TestNamespace));
            cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Namespace.OwnerTeam, "inline-updated"));
            cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Namespace.Description, "inline-description"));
            cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Sql.ExpectedRowVersion, version));
            cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Event.EventMessage, "inline-transaction"));
            cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Event.Actor, "inline-test"));
            cmd.Parameters.Add(dialect.CreateParameter(ActaSchema.Event.DetailsFormatId, JobPayloadFormat.Json.Id));
            cmd.Parameters.Add(
                dialect.CreateParameter(ActaSchema.Event.Details, validDetails ? EventDetails.Write(("reason", "inline-test")) : null)
            );
        };

    private async Task<NamespaceEntity> ReadAsync(CancellationToken ct) =>
        (await Db.From<NamespaceEntity>().Where(n => n.Id == TestNamespaceId).SingleOrDefaultAsync(ct))!;

    private Task<IReadOnlyList<EventEntity>> EventsAsync(CancellationToken ct) =>
        Db.From<EventEntity>().Where(e => e.NamespaceId == TestNamespaceId && e.EventCode == EventCode.NamespaceUpdated).ToListAsync(ct);

    [Fact(DisplayName = "An audit insert failure rolls back the namespace mutation")]
    public async Task Sql_failure_rolls_back_mutation()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = await ReadAsync(ct);
        // A JSON format id with no payload breaks ck_events_details_pair, so the audit insert fails after the namespace update.
        await Assert.ThrowsAnyAsync<DbException>(() =>
            Db.ExecuteAsync(Command, Bind(before.Version, validDetails: false), static _ => true, ct)
        );

        var after = await ReadAsync(ct);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.OwnerTeam, after.OwnerTeam);
        Assert.Empty(await EventsAsync(ct));
    }

    [Fact(DisplayName = "A mapper failure cannot replay a server commit; SQLite rolls back its owned transaction")]
    public async Task Mapper_failure_preserves_atomicity_without_replay()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = await ReadAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Db.ExecuteAsync<bool>(Command, Bind(before.Version), static _ => throw new InvalidOperationException("mapper failed"), ct)
        );

        var after = await ReadAsync(ct);
        var applied = after.Version - before.Version;
        Assert.InRange(applied, 0, Db.Provider == DbProvider.Sqlite ? 0 : 1);
        Assert.Equal(applied, (await EventsAsync(ct)).Count);
    }

    [Theory(DisplayName = "A mutation joins the caller's transaction without finalizing it")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Caller_controls_commit_or_rollback(bool commit)
    {
        var ct = TestContext.Current.CancellationToken;
        var before = await ReadAsync(ct);
        await using (var connection = await Db.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            var rows = await Db.ExecuteInTransactionAsync(
                transaction,
                Command,
                Bind(before.Version),
                static reader => Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture),
                ct
            );
            Assert.Equal(1, Assert.Single(rows));
            Assert.Same(connection, transaction.Connection);
            if (commit)
            {
                await transaction.CommitAsync(ct);
            }
            else
            {
                await transaction.RollbackAsync(ct);
            }
        }

        var after = await ReadAsync(ct);
        Assert.Equal(before.Version + (commit ? 1 : 0), after.Version);
        Assert.Equal(commit ? "inline-updated" : before.OwnerTeam, after.OwnerTeam);
        Assert.Equal(commit ? 1 : 0, (await EventsAsync(ct)).Count);
    }
}
