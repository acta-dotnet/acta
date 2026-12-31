using System.Data;
using System.Data.Common;
using Acta.Tests.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// When a step begins its transaction, and what it disposes when it ends: the transaction it began with that
/// transaction's connection, never a transaction a package began, and no transaction once its body passed it on to the
/// pool's next user.
/// </summary>
public sealed class StepTransactionTests
{
    [Fact]
    public async Task An_adopted_transaction_is_disposed_only_by_what_began_it()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var transaction = new CountingTransaction(connection);
        var step = Adopting();
        step.Start(transaction);
        // A context a package hands out disposes the transaction it began, as EF Core's does.
        step.AddContext(new Owner(transaction), () => null);

        await step.EndAsync();

        Assert.Equal(1, transaction.Disposals);
    }

    [Fact]
    public async Task A_transaction_the_step_began_is_disposed_by_the_step()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var transaction = new CountingTransaction(connection);
        var step = await BegunAsync(transaction, adopted: false);

        await step.EndAsync();

        Assert.Equal(1, transaction.Disposals);
    }

    [Fact]
    public async Task A_body_that_never_asks_begins_nothing()
    {
        var begun = 0;
        var step = new StepContext(jobId: 1, _ =>
        {
            begun++;
            throw new NotSupportedException();
        });

        await step.EndAsync();

        Assert.Equal(0, begun);
        Assert.Null(step.Opened);
    }

    [Fact]
    public async Task The_first_ask_begins_once_and_every_later_ask_answers_on_the_same_transaction()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var transaction = new CountingTransaction(connection);
        var begun = 0;
        var begin = Begins(transaction);
        var step = new StepContext(jobId: 1, ct =>
        {
            begun++;
            return begin(ct);
        });

        var first = await step.GetDbTransactionAsync();
        var same = await step.GetDbTransactionAsync();
        var on = await step.GetDbConnectionAsync();

        Assert.Equal(1, begun);
        Assert.Same(transaction, first);
        Assert.Same(transaction, same);
        Assert.Same(connection, on);
    }

    // The context's own connection carries its type mappings, which a connection of the ledger's would not.
    [Fact]
    public async Task After_a_packages_ask_began_the_transaction_the_steps_asks_answer_that_one()
    {
        using var packages = new SqliteConnection("Data Source=:memory:");
        var transaction = new CountingTransaction(packages);
        var step = Adopting();

        Assert.Same(transaction, step.Start(transaction));

        Assert.Same(transaction, await step.GetDbTransactionAsync());
        Assert.Same(packages, await step.GetDbConnectionAsync());
    }

    [Fact]
    public async Task Concurrent_getters_share_one_pending_open()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var pending = new TaskCompletionSource<DbTransaction>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var step = new StepContext(1, _ =>
        {
            calls++;
            return pending.Task;
        });
        var transaction = step.GetDbTransactionAsync();
        var opened = step.GetDbConnectionAsync();
        var end = step.SealAsync();
        Assert.False(end.IsCompleted);

        pending.SetResult(new CountingTransaction(connection));
        await end.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(1, calls);
        Assert.Same(connection, (await transaction).Connection);
        Assert.Same(connection, await opened);
    }

    [Fact]
    public async Task An_ask_after_the_step_ended_is_refused()
    {
        var step = Adopting();
        await step.EndAsync();

        var refused = await Assert.ThrowsAsync<ObjectDisposedException>(() => step.GetDbTransactionAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => step.GetDbConnectionAsync());
        Assert.Contains("await every ask of the step before its body returns", refused.Message, StringComparison.Ordinal);
    }

    // The body has returned: what an ask would answer now is closed with the step, before the step has ended.
    [Fact]
    public async Task An_ask_after_the_body_returned_is_refused()
    {
        var begun = 0;
        var step = new StepContext(jobId: 1, _ =>
        {
            begun++;
            throw new NotSupportedException();
        });
        await step.SealAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => step.GetDbTransactionAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => step.NextSequenceAsync("invoice"));

        Assert.Equal(0, begun);
    }

    // An interceptor of the application's runs inside the provider's open, and can hold the step.
    [Fact]
    public async Task An_ask_from_inside_the_call_that_begins_the_transaction_is_refused()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var transaction = new CountingTransaction(connection);
        var begin = Begins(transaction);
        StepContext? step = null;
        Task<DbTransaction>? inside = null;
        step = new StepContext(jobId: 1, ct =>
        {
            inside = step!.GetDbTransactionAsync();
            return begin(ct);
        });

        Assert.Same(transaction, await step.GetDbTransactionAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() => inside!);
    }

    // The same from a continuation of the call: the ask would wait for the begin that waits for it.
    [Fact]
    public async Task An_ask_from_a_continuation_of_the_call_that_begins_the_transaction_is_refused()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var begin = Begins(new CountingTransaction(connection));
        StepContext? step = null;
        step = new StepContext(jobId: 1, async ct =>
        {
            await Task.Yield();
            await step!.GetDbTransactionAsync();
            return await begin(ct);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            step.GetDbTransactionAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)
        );
    }

    // A body that returned without awaiting its take left it running: the step waits for it before it records.
    [Fact]
    public async Task A_take_the_body_did_not_await_is_waited_for()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var taken = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = new ScriptedSession(async (_, _) => await taken.Task).Services();
        var jobs = services.GetRequiredService<JobsOperations>();
        var step = new StepContext(jobId: 1, Begins(new CountingTransaction(connection)), jobs: jobs);

        var take = step.NextSequenceAsync("invoice");
        var settled = step.SealAsync();
        Assert.False(settled.IsCompleted);

        taken.SetResult(7);
        await settled.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Equal(7, await take);
        step.CheckForCommit();
    }

    // The step has one connection, which runs one command at a time.
    [Fact]
    public async Task Takes_side_by_side_run_in_turn_in_the_order_the_body_called_them()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var started = new List<string>();
        var first = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var services = new ScriptedSession(
            async (call, _) =>
            {
                var name = call.Get(ActaSchema.Sequence.SequenceName);
                started.Add(name);
                return name == "first" ? await first.Task : 2L;
            }
        ).Services();
        var jobs = services.GetRequiredService<JobsOperations>();
        var step = new StepContext(jobId: 1, Begins(new CountingTransaction(connection)), jobs: jobs);

        var one = step.NextSequenceAsync("first");
        var two = step.NextSequenceAsync("second");
        Assert.Equal(["first"], started);
        Assert.False(two.IsCompleted);

        first.SetResult(1);

        var numbers = await Task.WhenAll(one, two);

        Assert.Equal([1L, 2L], numbers);
        Assert.Equal(["first", "second"], started);
    }

    [Fact]
    public async Task A_name_no_sequence_can_have_is_refused_before_the_step_takes_a_connection()
    {
        var begun = 0;
        var step = new StepContext(jobId: 1, _ =>
        {
            begun++;
            throw new NotSupportedException();
        });

        await Assert.ThrowsAsync<ArgumentException>(() => step.NextSequenceAsync("invoice/2026"));

        Assert.Equal(0, begun);
    }

    [Fact]
    public async Task An_enqueue_and_a_number_outside_a_worker_say_what_they_need()
    {
        var step = new StepContext(jobId: 1, static _ => throw new NotSupportedException());

        var enqueue = await Assert.ThrowsAsync<InvalidOperationException>(() => step.EnqueueAsync(new Input(7)));
        var number = await Assert.ThrowsAsync<InvalidOperationException>(() => Adopting().NextSequenceAsync("invoice"));

        Assert.Contains("step.EnqueueAsync needs a job that a worker runs", enqueue.Message, StringComparison.Ordinal);
        Assert.Contains("step.NextSequenceAsync needs a job that a worker runs", number.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_body_can_ask_again_after_a_failed_open()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        var begin = Begins(new CountingTransaction(connection));
        var asked = 0;
        var step = new StepContext(jobId: 1, async ct =>
        {
            if (++asked == 1)
            {
                await Task.Yield();
                throw new TimeoutException("No connection was free.");
            }

            return await begin(ct);
        });

        await Assert.ThrowsAsync<TimeoutException>(() => step.GetDbTransactionAsync());
        Assert.Same(connection, await step.GetDbConnectionAsync());
        Assert.Equal(2, asked);
        await step.EndAsync();
    }

    // A body that returns without awaiting its ask left it running: the step waits for it, and ends what arrives.
    [Fact]
    public async Task A_transaction_that_arrives_while_the_step_ends_is_closed_with_it()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var transaction = new CountingTransaction(connection);
        var arrives = new TaskCompletionSource<DbTransaction>(TaskCreationOptions.RunContinuationsAsynchronously);
        var step = new StepContext(jobId: 1, _ => arrives.Task);

        var ask = step.GetDbTransactionAsync();
        var ending = step.EndAsync().AsTask();
        Assert.False(ending.IsCompleted);
        arrives.SetResult(transaction);
        await ending;

        Assert.Same(transaction, await ask);
        Assert.Equal(1, transaction.Disposals);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task A_broken_joiner_does_not_prevent_owner_cleanup_and_a_broken_owner_returns_the_connection()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var logger = new WorkerClaimerTests.RecordingLogger();
        var step = new StepContext(1, _ => throw new NotSupportedException(), log: logger, name: "save");
        step.Start(new CountingTransaction(connection));
        var disposed = new List<string>();
        step.AddContext(new BrokenOwner(disposed, "owner"), () => null);
        step.AddContext(new BrokenOwner(disposed, "joined"), () => null);
        step.AddContext(new BrokenOwner(disposed, "cancelled"), () => null);

        await step.EndAsync();

        Assert.Equal(["cancelled", "joined", "owner"], disposed);
        Assert.Equal(3, logger.Entries.Count);
        Assert.All(logger.Entries, entry => Assert.Contains("save", entry.Message, StringComparison.Ordinal));
        Assert.Equal(ConnectionState.Closed, connection.State);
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
        var step = await BegunAsync(transaction, adopted);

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
        var step = await BegunAsync(transaction, adopted: false);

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
        var step = await BegunAsync(new CountingTransaction(connection), adopted: false);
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
        var step = await BegunAsync(new CountingTransaction(connection), adopted: false);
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
        var step = await BegunAsync(new CountingTransaction(connection), adopted: false);
        step.Enter();
        // No session: both are refused before they would run a statement.
        var sequences = SequencesWithoutASession();

        var read = await Assert.ThrowsAsync<InvalidOperationException>(() => sequences.GetCurrentAsync("invoice", ct));
        var list = await Assert.ThrowsAsync<InvalidOperationException>(() => sequences.ListAsync(new ListSequencesQuery(), ct));

        Assert.Contains("Read it outside the step", read.Message, StringComparison.Ordinal);
        Assert.Contains("List them outside the step", list.Message, StringComparison.Ordinal);
    }

    /// <summary>What a step is made with when <paramref name="transaction"/> is the one begun for it.</summary>
    private static Func<CancellationToken, Task<DbTransaction>> Begins(DbTransaction transaction) => _ => Task.FromResult(transaction);

    /// <summary>A step that begins no transaction of its own, which a package's transaction is the first to reach.</summary>
    private static StepContext Adopting() => new(jobId: 1, static _ => throw new NotSupportedException());

    private static SequencesOperations SequencesWithoutASession() =>
        new(
            new NextSequenceHandler(null!),
            new EnsureSequenceHandler(null!),
            new GetCurrentSequenceHandler(null!),
            new ListSequencesHandler(null!)
        );

    /// <summary>
    /// A step holding <paramref name="transaction"/>: begun by the step on the connection the transaction names, or by a
    /// package whose context disposes it.
    /// </summary>
    private static async Task<StepContext> BegunAsync(CountingTransaction transaction, bool adopted)
    {
        if (!adopted)
        {
            var began = new StepContext(jobId: 1, Begins(transaction));
            Assert.Same(transaction, await began.GetDbTransactionAsync());
            return began;
        }

        var step = Adopting();
        step.Start(transaction);
        step.AddContext(new Owner(transaction), () => null);
        return step;
    }

    private sealed record Input(int Value);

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

    private sealed class BrokenOwner(List<string> disposed, string name) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            disposed.Add(name);
            if (name == "cancelled")
            {
                return ValueTask.FromCanceled(new CancellationToken(canceled: true));
            }
            if (name == "joined")
            {
                return ValueTask.FromException(new NotSupportedException(name));
            }
            throw new NotSupportedException(name);
        }
    }

    private sealed class Owner(DbTransaction transaction) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
    }
}
