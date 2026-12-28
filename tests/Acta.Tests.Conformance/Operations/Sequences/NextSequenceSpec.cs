using System.Data;
using System.Data.Common;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Sequences;

/// <summary>
/// Conformance for <c>NextSequence</c>, the take behind <see cref="ISequences"/>: a series starts at 1 and rises by one, a
/// number is given out only by the commit of the transaction it was taken in, takes of one name follow one another and
/// takes of two names do not meet, and a name that could share a counter with another is refused before it is bound. A
/// sequence is the ledger's, so every name here is the test's own.
/// </summary>
[ConformanceSpec(
    "next-sequence.gapless-series",
    "A take answers the next number of its name, and a rollback gives the number back",
    Area = "Sequences",
    Contract = "NextSequence answers 1 for a new name and one more for each committed take, and a number whose transaction rolled back is given out again."
)]
public sealed class NextSequenceSpec : ActaStorageTestBase<ConformanceFixture>
{
    /// <summary>A piece of the take's own text in every dialect, by which a waiting session is found.</summary>
    private const string TakeSql = "sequence_name";

    private SequencesOperations Sequences => Services.GetRequiredService<SequencesOperations>();

    [Fact(DisplayName = "A new name starts at 1 and rises by one, each name counts for itself, and letter case makes no second counter")]
    public async Task A_series_starts_at_one_and_rises()
    {
        var ct = TestContext.Current.CancellationToken;
        var (invoice, order) = (Unique("invoice"), Unique("order"));

        Assert.Equal(1, await Sequences.NextAsync(invoice, ct));
        Assert.Equal(2, await Sequences.NextAsync(invoice, ct));
        Assert.Equal(1, await Sequences.NextAsync(order, ct));
        Assert.Equal(3, await Sequences.NextAsync($" {invoice.ToUpperInvariant()} ", ct));

        Assert.Equal(3, await LastValueAsync(invoice, ct));
    }

    [Fact(DisplayName = "A number taken in a transaction is given out by its commit, and given back by its rollback")]
    public async Task A_rollback_gives_the_number_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        await using var connection = await Db.OpenConnectionAsync(ct);

        Assert.Equal(1, await TakeAsync(connection, name, commit: false, ct));
        Assert.Null(await LastValueAsync(name, ct));

        Assert.Equal(1, await TakeAsync(connection, name, commit: true, ct));
        Assert.Equal(2, await TakeAsync(connection, name, commit: false, ct));
        Assert.Equal(2, await TakeAsync(connection, name, commit: true, ct));
        Assert.Equal(2, await LastValueAsync(name, ct));
    }

    [Theory(DisplayName = "A take waits for the open transaction that took the same name before it, and reads what that one left")]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 1)]
    [InlineData(true, true, 3)]
    [InlineData(true, false, 2)]
    public async Task A_take_waits_for_the_one_before_it(bool exists, bool commit, long expected)
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer, so a second transaction cannot begin its take.");
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        if (exists)
        {
            Assert.Equal(1, await Sequences.NextAsync(name, ct));
        }

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var first = await connection.BeginTransactionAsync(ct);
        await Sequences.NextAsync(first, name, ct);

        var second = Sequences.NextAsync(name, ct);
        var wait = Db.Provider == DbProvider.SqlServer ? LockWait.ApplicationLock : LockWait.Row;
        await LockWaitProbe.WaitAsync(Db, TakeSql, wait, second, first, ct);
        await (commit ? first.CommitAsync(ct) : first.RollbackAsync(ct));

        Assert.Equal(expected, await second.WaitAsync(SpecWaits.Gate, ct));
    }

    [Fact(DisplayName = "First takes of one new name that race get different numbers with none left out")]
    public async Task Racing_first_takes_get_different_numbers()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var takes = Enumerable
            .Range(0, 12)
            .Select(async _ =>
            {
                await start.Task;
                return await Sequences.NextAsync(name, ct);
            })
            .ToArray();
        start.SetResult();

        var numbers = await Task.WhenAll(takes).WaitAsync(SpecWaits.Gate, ct);

        Assert.Equal(Enumerable.Range(1, 12).Select(n => (long)n), numbers.Order());
    }

    [Theory(DisplayName = "Takes of two names do not wait for each other, whether their counters exist or not")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Takes_of_two_names_do_not_meet(bool exist)
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite runs one writer, whatever the names are.");
        var ct = TestContext.Current.CancellationToken;
        // Neighbours in the key's order, with no other spec's name between them, so a lock on the gap would show.
        var invoice = Unique("invoice");
        string[] names = [invoice + "-a", invoice + "-b", invoice + "-c"];
        if (exist)
        {
            foreach (var name in names)
            {
                await Sequences.NextAsync(name, ct);
            }
        }

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var held = await connection.BeginTransactionAsync(ct);
        await Sequences.NextAsync(held, names[1], ct);

        var expected = exist ? 2 : 1;
        Assert.Equal(expected, await Sequences.NextAsync(names[0], ct).WaitAsync(SpecWaits.Gate, ct));
        Assert.Equal(expected, await Sequences.NextAsync(names[2], ct).WaitAsync(SpecWaits.Gate, ct));
        await held.CommitAsync(ct);
    }

    [Fact(DisplayName = "A caller's transaction stays open and usable after a take, and after one its counter refused")]
    public async Task A_take_leaves_the_callers_transaction_usable()
    {
        var ct = TestContext.Current.CancellationToken;
        var (spent, name) = (Unique("spent"), Unique("invoice"));
        await SeedAsync(spent, long.MaxValue, ct);
        await using var connection = await Db.OpenConnectionAsync(ct);

        await InCallerTransactionAsync(
            connection,
            async transaction =>
            {
                Assert.Equal(1, await Sequences.NextAsync(transaction, name, ct));
                await Assert.ThrowsAsync<InvalidOperationException>(() => Sequences.NextAsync(transaction, spent, ct));
                Assert.Equal(2, await Sequences.NextAsync(transaction, name, ct));
                await transaction.CommitAsync(ct);
            },
            ct
        );

        Assert.Equal(2, await LastValueAsync(name, ct));
    }

    [Fact(DisplayName = "A counter gives out the largest number once and then refuses, and its row stays as it is")]
    public async Task A_counter_ends_at_the_largest_number()
    {
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        await SeedAsync(name, long.MaxValue - 1, ct);

        Assert.Equal(long.MaxValue, await Sequences.NextAsync(name, ct));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Sequences.NextAsync(name, ct));

        Assert.Contains("has given out its last number", refused.Message, StringComparison.Ordinal);
        Assert.Equal(long.MaxValue, await LastValueAsync(name, ct));
    }

    [Theory(DisplayName = "A take on a caller's transaction above read committed answers the next number")]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Serializable)]
    public async Task A_take_runs_above_read_committed(IsolationLevel isolation)
    {
        Assert.SkipWhen(Db.Provider == DbProvider.Sqlite, "SQLite has one isolation level for a writer.");
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        await using var connection = await Db.OpenConnectionAsync(ct);
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(isolation, ct);
            Assert.Equal(1, await Sequences.NextAsync(transaction, name, ct));
            Assert.Equal(2, await Sequences.NextAsync(transaction, name, ct));
            await transaction.CommitAsync(ct);
        }
        finally
        {
            // SQL Server keeps the level on the session, and the pool hands the session to the product next.
            await using var reset = connection.CreateCommand();
            reset.CommandText = "SET TRANSACTION ISOLATION LEVEL READ COMMITTED";
            await reset.ExecuteNonQueryAsync(CancellationToken.None);
        }

        Assert.Equal(3, await Sequences.NextAsync(name, ct));
    }

    [Fact(DisplayName = "On PostgreSQL a repeatable-read transaction whose snapshot another take has passed is asked to restart")]
    public async Task A_stale_snapshot_restarts_the_callers_transaction()
    {
        Assert.SkipUnless(
            Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer == PgServer.PostgreSql,
            "SQL Server's locking levels wait and read the current row, and the other servers restart by rules of their own."
        );
        var ct = TestContext.Current.CancellationToken;
        var name = Unique("invoice");
        Assert.Equal(1, await Sequences.NextAsync(name, ct));
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using (var stale = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
        {
            // The snapshot is taken by the transaction's first statement, a take of another name.
            await Sequences.NextAsync(stale, Unique("other"), ct);
            Assert.Equal(2, await Sequences.NextAsync(name, ct));

            var conflict = await Assert.ThrowsAnyAsync<DbException>(() => Sequences.NextAsync(stale, name, ct));
            Assert.Equal("40001", conflict.SqlState);
            await stale.RollbackAsync(ct);
        }

        Assert.Equal(3, await TakeAsync(connection, name, commit: true, ct));
    }

    [Theory(DisplayName = "A name a lane would refuse, one past 64 characters and Acta's own names are refused before anything is stored")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("invoice/2026")]
    [InlineData("-invoice")]
    [InlineData("sys")]
    [InlineData("SYS.invoice")]
    [InlineData("locks_fence_seq")]
    [InlineData(" LOCKS_FENCE_SEQ ")]
    [InlineData("a234567890123456789012345678901234567890123456789012345678901234x")]
    public async Task A_refused_name_stores_nothing(string name)
    {
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAnyAsync<ArgumentException>(() => Sequences.NextAsync(name, ct));

        // The literal names Acta's own row, which only a lock acquire moves, so the refused spellings are what is looked for.
        Assert.Null(await LastValueAsync(name.Trim() == "locks_fence_seq" ? "LOCKS_FENCE_SEQ" : name, ct));
    }

    [Fact(DisplayName = "Two names of 64 characters that differ in the last one are two counters")]
    public async Task Names_of_full_length_do_not_share_a_counter()
    {
        var ct = TestContext.Current.CancellationToken;
        var stem = Unique("invoice").PadRight(63, 'x');

        Assert.Equal(1, await Sequences.NextAsync(stem + "a", ct));
        Assert.Equal(1, await Sequences.NextAsync(stem + "b", ct));
    }

    private Task<long> TakeAsync(DbConnection connection, string name, bool commit, CancellationToken ct) =>
        InCallerTransactionAsync(
            connection,
            async transaction =>
            {
                var number = await Sequences.NextAsync(transaction, name, ct);
                await (commit ? transaction.CommitAsync(ct) : transaction.RollbackAsync(ct));
                return number;
            },
            ct
        );

    private async Task<long?> LastValueAsync(string name, CancellationToken ct) =>
        (await Db.From<SequenceEntity>().Where(s => s.SequenceName == name).SingleOrDefaultAsync(ct))?.LastValue;

    private Task SeedAsync(string name, long lastValue, CancellationToken ct) =>
        Db.ExecuteRawAsync(
            "INSERT INTO {schema}.sequences (sequence_name, last_value) VALUES (@p_name, @p_last)",
            ct,
            ("@p_name", name),
            ("@p_last", lastValue)
        );
}
