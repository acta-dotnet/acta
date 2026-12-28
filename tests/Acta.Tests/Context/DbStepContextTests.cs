using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// What a database step disposes when it ends: the transaction it began, never one a package began, and neither once
/// its body passed the transaction on to the pool's next user.
/// </summary>
public sealed class DbStepContextTests
{
    [Fact]
    public async Task An_adopted_transaction_is_disposed_only_by_what_began_it()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var transaction = new CountingTransaction(connection);
        var step = new DbStepContext(jobId: 1, static () => throw new NotSupportedException());
        step.Adopt(transaction);
        // A context a package hands out disposes the transaction it began, as EF Core's does.
        step.Handed[typeof(Owner)] = new Owner(transaction);

        await step.EndAsync();

        Assert.Equal(1, transaction.Disposals);
    }

    [Fact]
    public async Task A_transaction_the_step_began_is_disposed_by_the_step()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var transaction = new CountingTransaction(connection);
        var step = new DbStepContext(jobId: 1, () => transaction);
        Assert.Same(transaction, step.Transaction);

        await step.EndAsync();

        Assert.Equal(1, transaction.Disposals);
    }

    // Npgsql's transaction refuses to name its connection once the body disposed it, and names the connection of the
    // pool's next user once the body closed the step's too.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_transaction_its_body_passed_on_is_disposed_by_nothing_and_the_steps_connection_closes(bool adopted, bool revived)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var transaction = new CountingTransaction(connection);
        var step = Begun(transaction, adopted);

        using var strangers = new SqliteConnection("Data Source=:memory:");
        transaction.Now = strangers;
        transaction.Refuses = !revived;
        await step.EndAsync();

        Assert.Equal(0, transaction.Disposals);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task A_finished_transaction_that_names_no_connection_ends_as_any_other()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var transaction = new CountingTransaction(connection);
        var step = Begun(transaction, adopted: false);

        // SqlClient's and SQLite's name no connection once they committed, and neither is ever handed on.
        transaction.Now = null;
        await step.EndAsync();

        Assert.Equal(1, transaction.Disposals);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task A_number_in_a_steps_body_is_refused_on_no_transaction_and_on_another_than_the_steps()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var step = Begun(new CountingTransaction(connection), adopted: false);
        step.Enter();
        // No session: each take is refused before it would run a statement.
        var sequences = SequencesWithoutASession();

        var apart = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sequences.NextAsync("invoice", TestContext.Current.CancellationToken)
        );
        var elsewhere = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sequences.NextAsync(new CountingTransaction(connection), "invoice", TestContext.Current.CancellationToken)
        );

        Assert.Contains("step.NextSequenceAsync", apart.Message, StringComparison.Ordinal);
        Assert.Equal(apart.Message, elsewhere.Message);
    }

    [Fact]
    public async Task A_floor_in_a_steps_body_is_refused()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var step = Begun(new CountingTransaction(connection), adopted: false);
        step.Enter();
        // No session: the floor is refused before it would run a statement.
        var sequences = SequencesWithoutASession();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sequences.EnsureAsync("invoice", 104283, TestContext.Current.CancellationToken)
        );

        Assert.Contains("where the application starts", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_read_or_a_list_of_sequences_in_a_steps_body_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var connection = new SqliteConnection("Data Source=:memory:");
        var step = Begun(new CountingTransaction(connection), adopted: false);
        step.Enter();
        // No session: both are refused before they would run a statement.
        var sequences = SequencesWithoutASession();

        var read = await Assert.ThrowsAsync<InvalidOperationException>(() => sequences.GetCurrentAsync("invoice", ct));
        var list = await Assert.ThrowsAsync<InvalidOperationException>(() => sequences.ListAsync(new ListSequencesQuery(), ct));

        Assert.Contains("Read it outside the step", read.Message, StringComparison.Ordinal);
        Assert.Contains("List them outside the step", list.Message, StringComparison.Ordinal);
    }

    private static SequencesOperations SequencesWithoutASession() =>
        new(
            new NextSequenceHandler(null!),
            new EnsureSequenceHandler(null!),
            new GetCurrentSequenceHandler(null!),
            new ListSequencesHandler(null!)
        );

    /// <summary>A step holding <paramref name="transaction"/>: begun by the step, or by a package whose context disposes it.</summary>
    private static DbStepContext Begun(CountingTransaction transaction, bool adopted)
    {
        if (!adopted)
        {
            var began = new DbStepContext(jobId: 1, () => transaction);
            Assert.Same(transaction, began.Transaction);
            return began;
        }

        var step = new DbStepContext(jobId: 1, static () => throw new NotSupportedException());
        step.Adopt(transaction);
        step.Handed[typeof(Owner)] = new Owner(transaction);
        return step;
    }

    private sealed class CountingTransaction(DbConnection connection) : DbTransaction
    {
        public int Disposals { get; private set; }

        /// <summary>The connection the transaction names, the one it began on until a fact says otherwise.</summary>
        public DbConnection? Now { get; set; } = connection;

        /// <summary>Whether the transaction refuses to name its connection, as a disposed Npgsql transaction does.</summary>
        public bool Refuses { get; set; }

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => Refuses ? throw new ObjectDisposedException(nameof(CountingTransaction)) : Now;

        public override void Commit() { }

        public override void Rollback() { }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Disposals++;
            }

            base.Dispose(disposing);
        }
    }

    private sealed class Owner(DbTransaction transaction) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
