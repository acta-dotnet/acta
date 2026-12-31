using System.Data;
using System.Data.Common;
using System.Globalization;
using Acta.EntityFrameworkCore;
using Acta.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>
/// A context a step hands out is on the step's transaction from the ask on, on one provider:
/// its rows and staged jobs are stored with the step's record or not at all, and a body that would leave the step
/// unable to promise that is refused. Each spec runs <see cref="StepOrders"/> once under a number of its own.
/// </summary>
public abstract partial class StepDbContextSpec(DbProvider provider, TestDatabases databases)
{
    private string TestId { get; } = Random.Shared.NextInt64(1L << 48).ToString("x12", CultureInfo.InvariantCulture);

    private ShopDatabase Database => databases.For(provider);

    private IActaTestHost Host => Database.Host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Unique(string name) => name + "-" + TestId;

    [Fact]
    public async Task A_row_and_its_staged_job_are_stored_with_the_steps_record()
    {
        var number = Unique("saved");

        var (job, status) = await RunAsync(number, StepOrders.Save);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await OrdersAsync(number));
        Assert.Equal(1, await JobsAsync(number));
        Assert.NotEqual(0, await Host.Jobs.GetStepResultOrDefaultAsync<int>(job, StepOrders.Step, Ct));
    }

    [Fact]
    public async Task A_body_that_throws_after_its_save_stores_no_row_no_job_and_no_record()
    {
        var number = Unique("thrown");

        var (job, status) = await RunAsync(number, StepOrders.SaveThenThrow);

        Assert.Equal(ActaRunStatus.Failed, status);
        Assert.Equal(0, await OrdersAsync(number));
        Assert.Equal(0, await JobsAsync(number));
        Assert.Empty((await Host.Jobs.ListStepsAsync(new ListJobStepsQuery(job), Ct)).Items);
    }

    [Theory]
    [InlineData(StepOrders.TwoContexts, ActaRunStatus.Succeeded, 1)]
    [InlineData(StepOrders.TwoContextsThenThrow, ActaRunStatus.Failed, 0)]
    public async Task Two_context_types_save_on_the_steps_one_transaction(string mode, ActaRunStatus expected, int stored)
    {
        var number = Unique("two");

        var (_, status) = await RunAsync(number, mode);

        Assert.Equal(expected, status);
        Assert.Equal(stored, await OrdersAsync(number));
        Assert.Equal(stored, await NotesAsync(number));
    }

    [Theory]
    [InlineData(StepOrders.NumberFromStep, ActaRunStatus.Succeeded, 1)]
    [InlineData(StepOrders.NumberFromContext, ActaRunStatus.Succeeded, 1)]
    [InlineData(StepOrders.NumberThenThrow, ActaRunStatus.Failed, 0)]
    public async Task A_number_and_the_row_that_carries_it_are_stored_on_the_steps_transaction(
        string mode,
        ActaRunStatus expected,
        int stored
    )
    {
        var number = Unique(mode);

        var (_, status) = await RunAsync(number, mode);

        Assert.Equal(expected, status);
        Assert.Equal(stored, await OrdersAsync(number + "-1"));
        Assert.Equal(stored + 1, await Host.Jobs.Sequences.NextAsync(number, Ct));
    }

    [Theory]
    [InlineData(StepOrders.Pooled)]
    [InlineData(StepOrders.Retrying)]
    public async Task A_pooled_registration_and_a_retrying_one_save_on_the_steps_transaction(string mode)
    {
        var number = Unique(mode);

        var (_, status) = await RunAsync(number, mode);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await NotesAsync(number));
    }

    [Theory]
    [InlineData(StepOrders.UnsavedChange, "has changes its body did not save")]
    [InlineData(StepOrders.UnsavedJob, "has staged jobs its body did not save")]
    [InlineData(StepOrders.KeptChanges, "SaveChangesAsync(false) is refused on the step's transaction")]
    [InlineData(StepOrders.Injected, "was not handed out by step 'place-order'")]
    [InlineData(StepOrders.Disposed, "its body disposed ShopDb")]
    [InlineData(StepOrders.Plain, "PlainDb is not registered with UseActa()")]
    [InlineData(StepOrders.Elsewhere, "ElsewhereDb is configured for database")]
    public async Task A_body_the_step_cannot_commit_for_fails_with_its_reason_and_stores_nothing(string mode, string reason)
    {
        var number = Unique(mode);

        var (job, status) = await RunAsync(number, mode);

        Assert.Equal(ActaRunStatus.Failed, status);
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains(reason, StringComparison.Ordinal) == true);
        Assert.Equal(0, await OrdersAsync(number));
        Assert.Equal(0, await NotesAsync(number));
        Assert.Equal(0, await JobsAsync(number));
    }

    [Fact]
    public async Task A_caught_failed_save_commits_the_previous_order_when_nothing_is_left_unsaved()
    {
        var number = Unique("caught");
        var (job, status) = await RunAsync(number, StepOrders.CaughtSave);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await OrdersAsync(number));
        Assert.Single((await Host.Jobs.ListStepsAsync(new ListJobStepsQuery(job), Ct)).Items);
    }

    [Theory]
    [InlineData(StepOrders.UnsavedChange, ActaRunStatus.Failed, "has changes its body did not save")]
    [InlineData(StepOrders.Injected, ActaRunStatus.Retrying, "was not handed out by step 'place-order'")]
    [InlineData(StepOrders.StagedApart, ActaRunStatus.Retrying, "a job staged on it would be stored apart from the step")]
    public async Task An_unsaved_change_is_final_and_an_uncaught_refusal_allows_a_retry(string mode, ActaRunStatus expected, string reason)
    {
        var number = Unique(mode);
        var job = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.StepOrderSpare(new StepOrderWithSpare(number, mode)), ct: Ct);

        Assert.Equal(expected, await Host.RunOnceAsync(job.JobRef, Ct));

        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job.JobRef, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains(reason, StringComparison.Ordinal) == true);
        Assert.Equal(0, await OrdersAsync(number));
    }

    [Fact]
    public async Task A_body_that_gives_the_contexts_connection_back_fails_the_step_and_the_pools_next_user_keeps_its_transaction()
    {
        Assert.SkipUnless(provider == DbProvider.Postgres, "Only Npgsql hands a pooled connection's transaction object to its next user.");
        var number = Unique("given-back");
        var sentinel = Unique("sentinel");

        // The pool's next user holds the transaction object the body disposed, with a note written, while the step ends.
        ShopDb? next = null;
        DbTransaction? borrowed = null;
        string? transactionId = null;
        StepOrders.AfterDisposal(number, async disposed =>
        {
            (next, borrowed) = await BorrowAsync(disposed);
            await StepOrders.InsertNoteAsync(borrowed!.Connection!, borrowed, sentinel, Ct);
            transactionId = await TransactionIdAsync(borrowed);
        });

        var (job, status) = await RunAsync(number, StepOrders.GivenBack);

        await using (next)
        {
            Assert.Equal(ActaRunStatus.Failed, status);
            var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
            Assert.Contains(events.Items, e => e.Message?.Contains("disposed the step's transaction", StringComparison.Ordinal) == true);
            Assert.Equal(transactionId, await TransactionIdAsync(borrowed!));
            await borrowed!.CommitAsync(Ct);
        }

        Assert.Equal(1, await NotesAsync(sentinel));
        Assert.Equal(0, await OrdersAsync(number));
    }

    [Fact]
    public async Task Before_its_first_ask_a_step_holds_nothing_and_the_ask_puts_the_context_on_its_transaction()
    {
        var number = Unique("ask");
        var ran = false;
        StepOrders.Script(number, async step =>
        {
            Assert.Null(step.Opened);
            var db = await step.GetDbContextAsync<ShopDb>();
            Assert.NotNull(step.Opened);
            Assert.Same(step.Opened, db.Database.CurrentTransaction?.GetDbTransaction());
            Assert.Equal(ConnectionState.Open, db.Database.GetDbConnection().State);
            // The context asked first: the step's connection and transaction are the context's own.
            Assert.Same(db.Database.GetDbConnection(), await step.GetDbConnectionAsync());
            Assert.Same(step.Opened, await step.GetDbTransactionAsync());
            db.Orders.Add(new Order { Number = number });
            await db.SaveChangesAsync(Ct);
            ran = true;
        });

        var (_, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.True(ran);
        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await OrdersAsync(number));
    }

    [Theory]
    [InlineData(false, ActaRunStatus.Succeeded, 1)]
    [InlineData(true, ActaRunStatus.Failed, 0)]
    public async Task Saved_rows_are_unseen_until_the_step_commits_and_stand_or_fall_with_its_record(
        bool fail,
        ActaRunStatus expected,
        int stored
    )
    {
        var number = Unique("unseen");
        var ran = false;
        StepOrders.Script(number, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            db.Orders.Add(new Order { Number = number });
            await db.SaveChangesAsync(Ct);
            Assert.Equal(1, await db.Orders.CountAsync(o => o.Number == number, Ct));
            Assert.Equal(0, await OrdersAsync(number));
            ran = true;
            if (fail)
            {
                throw new InvalidOperationException("The body throws after its save.");
            }
        });

        var (job, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.True(ran);
        Assert.Equal(expected, status);
        Assert.Equal(stored, await OrdersAsync(number));
        Assert.Equal(stored, (await Host.Jobs.ListStepsAsync(new ListJobStepsQuery(job), Ct)).Items.Count);
        if (!fail)
        {
            Assert.Equal(7, await Host.Jobs.GetStepResultOrDefaultAsync<int>(job, StepOrders.Step, Ct));
        }
    }

    [Theory]
    [InlineData("update", false)]
    [InlineData("update", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    [InlineData("sql", false)]
    [InlineData("sql", true)]
    [InlineData("update-sync", true)]
    [InlineData("sql-sync", true)]
    [InlineData("save-sync", true)]
    public async Task A_write_that_is_no_awaited_save_is_on_the_steps_transaction(string write, bool fail)
    {
        var number = Unique("write-" + write);
        var changed = Unique("changed");
        await using (var seed = Plain())
        {
            seed.Notes.Add(new Note { Text = number });
            await seed.SaveChangesAsync(Ct);
        }
        var ran = false;
        StepOrders.Script(number, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            var mine = db.Notes.Where(n => n.Text == number);
            var table = provider == DbProvider.SqlServer ? "dbo.shop_notes" : "shop_notes";
            var sql = $"UPDATE {table} SET \"Text\" = {{0}} WHERE \"Text\" = {{1}}";
            var rows = write switch
            {
                "update" => await mine.ExecuteUpdateAsync(s => s.SetProperty(n => n.Text, changed), Ct),
                "delete" => await mine.ExecuteDeleteAsync(Ct),
                "sql" => await db.Database.ExecuteSqlRawAsync(sql, [changed, number], Ct),
                "update-sync" => mine.ExecuteUpdate(s => s.SetProperty(n => n.Text, changed)),
                "sql-sync" => db.Database.ExecuteSqlRaw(sql, changed, number),
                _ => SaveSync(db, mine, changed),
            };
            Assert.Equal(1, rows);
            Assert.Same(step.Opened, db.Database.CurrentTransaction?.GetDbTransaction());
            Assert.Equal(1, await NotesAsync(number));
            ran = true;
            if (fail)
            {
                throw new InvalidOperationException("The body throws after its write.");
            }
        });

        var (job, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.True(ran);
        Assert.Equal(fail ? ActaRunStatus.Failed : ActaRunStatus.Succeeded, status);
        Assert.Equal(fail ? 1 : 0, await NotesAsync(number));
        Assert.Equal(fail || write == "delete" ? 0 : 1, await NotesAsync(changed));
        Assert.Equal(fail ? 0 : 1, (await Host.Jobs.ListStepsAsync(new ListJobStepsQuery(job), Ct)).Items.Count);
    }

    // SQL that writes and answers rows is sent as a query. Through the step's context it is inside the transaction as
    // every command is, with or without a LINQ operator over it.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Sql_of_the_bodys_own_that_writes_is_on_the_steps_transaction(bool sync, bool fail)
    {
        var number = Unique("own-sql");
        var ran = false;
        StepOrders.Script(number, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            var sql =
                provider == DbProvider.SqlServer
                    ? "INSERT INTO dbo.shop_notes (\"Text\") OUTPUT inserted.\"Id\" AS \"Value\" VALUES ({0})"
                    : "INSERT INTO shop_notes (\"Text\") VALUES ({0}) RETURNING \"Id\" AS \"Value\"";
            var written = db.Database.SqlQueryRaw<int>(sql, number);
            var ids = sync ? written.ToList() : await written.ToListAsync(Ct);
            Assert.Single(ids);
            Assert.Equal(0, await NotesAsync(number));
            ran = true;
            if (fail)
            {
                throw new InvalidOperationException("The body throws after its write.");
            }
        });

        var (job, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.True(ran);
        Assert.Equal(fail ? ActaRunStatus.Failed : ActaRunStatus.Succeeded, status);
        Assert.Equal(fail ? 0 : 1, await NotesAsync(number));
        Assert.Equal(fail ? 0 : 1, (await Host.Jobs.ListStepsAsync(new ListJobStepsQuery(job), Ct)).Items.Count);
    }

    // EF Core sends a query it composes over as a LINQ query, so nothing marks this one as the body's own SQL.
    [Fact]
    public async Task A_function_that_writes_called_from_a_composed_query_is_on_the_steps_transaction()
    {
        Assert.SkipUnless(provider == DbProvider.Postgres, "Only PostgreSQL has a function that writes and answers a query.");
        var number = Unique("function");
        var function = "shop_note_add_" + TestId;
        var create =
            "CREATE FUNCTION "
            + function
            + "(t text) RETURNS integer LANGUAGE sql AS 'INSERT INTO shop_notes (\"Text\") VALUES (t) RETURNING \"Id\"'";
        var call = "SELECT " + function + "({0}) AS \"Value\"";
        var remove = "DROP FUNCTION " + function + "(text)";
        await using (var seed = Plain())
        {
            await seed.Database.ExecuteSqlRawAsync(create, Ct);
        }
        try
        {
            var ran = false;
            StepOrders.Script(number, async step =>
            {
                var db = await step.GetDbContextAsync<ShopDb>();
                Assert.True(await db.Database.SqlQueryRaw<int>(call, number).SingleAsync(Ct) > 0);
                ran = true;
                throw new InvalidOperationException("The body throws after its write.");
            });

            var (_, status) = await RunAsync(number, StepOrders.Scripted);

            Assert.True(ran);
            Assert.Equal(ActaRunStatus.Failed, status);
            Assert.Equal(0, await NotesAsync(number));
        }
        finally
        {
            await using var drop = Plain();
            await drop.Database.ExecuteSqlRawAsync(remove, CancellationToken.None);
        }
    }

    // The context is in the step's transaction from the ask on, so EF Core refuses a second one.
    [Fact]
    public async Task A_transaction_the_body_begins_on_the_steps_context_is_refused_and_nothing_commits_apart()
    {
        var number = Unique("own-transaction");
        await using (var seed = Plain())
        {
            seed.Notes.Add(new Note { Text = number });
            await seed.SaveChangesAsync(Ct);
        }
        var began = false;
        StepOrders.Script(number, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            await using var own = await db.Database.BeginTransactionAsync(Ct);
            began = true;
            await db.Notes.Where(n => n.Text == number).ExecuteDeleteAsync(Ct);
            await own.CommitAsync(Ct);
        });

        var (_, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.False(began);
        Assert.Equal(ActaRunStatus.Failed, status);
        Assert.Equal(1, await NotesAsync(number));
    }

    [Fact]
    public async Task A_caught_cancelled_save_commits_the_earlier_note_when_nothing_is_left_unsaved()
    {
        var number = Unique("cancelled");
        StepOrders.Script(number, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            db.Notes.Add(new Note { Text = number });
            await db.SaveChangesAsync(Ct);
            db.Orders.Add(new Order { Number = number });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(new CancellationToken(canceled: true)));
            db.ChangeTracker.Clear();
        });

        var (_, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await NotesAsync(number));
        Assert.Equal(0, await OrdersAsync(number));
    }

    [Fact]
    public async Task Two_asks_for_one_context_type_side_by_side_are_answered_one_context()
    {
        var number = Unique("side-by-side");
        var same = false;
        StepOrders.Script(number, async step =>
        {
            var first = step.GetDbContextAsync<ShopDb>();
            var second = step.GetDbContextAsync<ShopDb>();
            var contexts = await Task.WhenAll(first, second);
            same = ReferenceEquals(contexts[0], contexts[1]);
            contexts[0].Orders.Add(new Order { Number = number });
            await contexts[0].SaveChangesAsync(Ct);
        });

        var (_, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.True(same);
        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await OrdersAsync(number));
    }

    [Fact]
    public async Task A_context_asked_for_after_the_step_ended_is_refused()
    {
        var number = Unique("ended");
        StepContext? ended = null;
        StepOrders.Script(number, async step =>
        {
            await step.GetDbContextAsync<ShopDb>();
            ended = step;
        });

        var (_, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => ended!.GetDbContextAsync<ShopDb>());
    }

    // The body left its ask running: the step waits for it, and what the ask made is closed with the step.
    [Fact]
    public async Task A_body_that_returns_without_awaiting_its_ask_leaves_nothing_open()
    {
        var number = Unique("unawaited");
        Task<ShopDb>? unawaited = null;
        StepOrders.Script(number, step =>
        {
            unawaited = step.GetDbContextAsync<ShopDb>();
            return Task.CompletedTask;
        });

        var (_, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        var db = await unawaited!;
        Assert.Throws<ObjectDisposedException>(() => db.Orders.Count());
    }

    [Fact]
    public async Task A_context_its_body_took_off_the_steps_transaction_fails_the_step()
    {
        var number = Unique("taken-off");
        StepOrders.Script(number, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            db.Database.UseTransaction(null);
        });

        var (job, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Failed, status);
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains("took ShopDb off the step's transaction", StringComparison.Ordinal) == true);
    }

    // The handler's injected context is one: its save is refused already, and so is a command that writes without one.
    [Theory]
    [InlineData("update")]
    [InlineData("delete-sync")]
    [InlineData("delete")]
    [InlineData("interpolated")]
    [InlineData("sql")]
    public async Task A_write_without_a_save_on_a_context_the_step_did_not_hand_out_is_refused_and_a_read_is_not(string write)
    {
        var number = Unique("apart-" + write);
        await using (var seed = Plain())
        {
            seed.Notes.Add(new Note { Text = number });
            await seed.SaveChangesAsync(Ct);
        }
        var read = 0;
        StepOrders.Script(number, async step =>
        {
            await step.GetDbContextAsync<ShopDb>();
            var injected = (ShopDb)step.Services!.GetService(typeof(ShopDb))!;
            var mine = injected.Notes.Where(n => n.Text == number);
            read = await mine.CountAsync(Ct);
            var table = provider == DbProvider.SqlServer ? "dbo.shop_notes" : "shop_notes";
            var sql = $"DELETE FROM {table} WHERE \"Text\" = {{0}}";
            _ = write switch
            {
                "update" => await mine.ExecuteUpdateAsync(s => s.SetProperty(n => n.Text, number + "-changed"), Ct),
                "delete-sync" => mine.ExecuteDelete(),
                "delete" => await mine.ExecuteDeleteAsync(Ct),
                "interpolated" => await injected.Database.ExecuteSqlAsync($"DELETE FROM shop_notes WHERE \"Text\" = {number}", Ct),
                _ => await injected.Database.ExecuteSqlRawAsync(sql, [number], Ct),
            };
        });

        var (job, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.Equal(1, read);
        Assert.Equal(ActaRunStatus.Failed, status);
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e =>
            e.Message?.Contains("was not handed out by step 'place-order'", StringComparison.Ordinal) == true
        );
        Assert.Equal(1, await NotesAsync(number));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_enqueue_off_the_steps_transaction_is_refused_after_the_first_ask(bool onAnother)
    {
        Assert.SkipWhen(
            onAnother && provider == DbProvider.Sqlite,
            "SQLite has one write lock, which the step's transaction holds: a second transaction cannot begin beside it."
        );
        var number = Unique("enqueue-apart");
        StepOrders.Script(number, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            db.Orders.Add(new Order { Number = number });
            await db.SaveChangesAsync(Ct);
            var invoice = EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, number));
            if (onAnother)
            {
                await using var other = Plain();
                await using var apart = await other.Database.BeginTransactionAsync(Ct);
                await Host.Jobs.EnqueueAsync(apart.GetDbTransaction(), invoice, o => o.CorrelationKey(number), Ct);
                await apart.CommitAsync(Ct);
            }
            else
            {
                await Host.Jobs.EnqueueAsync(invoice, o => o.CorrelationKey(number), Ct);
            }
        });

        var (job, status) = await RunAsync(number, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Failed, status);
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains("goes on the step's transaction", StringComparison.Ordinal) == true);
        Assert.Equal(0, await JobsAsync(number));
        Assert.Equal(0, await OrdersAsync(number));
    }

    private static int SaveSync(ShopDb db, IQueryable<Note> mine, string changed)
    {
        mine.Single().Text = changed;
        return db.SaveChanges();
    }

    /// <summary>
    /// Begins transactions on contexts of the shop's connection string until one is the very transaction object
    /// <paramref name="disposed"/>: the connection the body gave back to the pool.
    /// </summary>
    private async Task<(ShopDb? Context, DbTransaction? Transaction)> BorrowAsync(DbTransaction disposed)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var db = Plain();
            var transaction = (await db.Database.BeginTransactionAsync(Ct)).GetDbTransaction();
            if (ReferenceEquals(transaction, disposed))
            {
                return (db, transaction);
            }

            await db.DisposeAsync();
            await Task.Delay(25, Ct);
        }

        Assert.Fail("The pool never handed out the connection the body gave back.");
        return default;
    }

    /// <summary>The id of the transaction the server has open for <paramref name="transaction"/>'s connection.</summary>
    private static async Task<string?> TransactionIdAsync(DbTransaction transaction)
    {
        await using var read = transaction.Connection!.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT txid_current()::text";
        return (string?)await read.ExecuteScalarAsync(Ct);
    }

    private async Task<(JobRef Job, ActaRunStatus Status)> RunAsync(string number, string mode)
    {
        var job = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.StepOrder(new StepOrder(number, mode)), ct: Ct);
        return (job.JobRef, await Host.RunOnceAsync(job.JobRef, Ct));
    }

    /// <summary>The jobs carrying <paramref name="correlationKey"/>, committed ones only.</summary>
    private async Task<int> JobsAsync(string correlationKey) =>
        (await Host.Jobs.ListAsync(new ListJobsQuery(JobNamespace: Database.Namespace, CorrelationKey: correlationKey), Ct)).Items.Count;

    private async Task<int> OrdersAsync(string prefix)
    {
        await using var db = Plain();
        return await db.Orders.CountAsync(o => o.Number.StartsWith(prefix), Ct);
    }

    private async Task<int> NotesAsync(string prefix)
    {
        await using var db = Plain();
        return await db.Notes.CountAsync(n => n.Text.StartsWith(prefix), Ct);
    }

    /// <summary>A context of its own, without Acta, so a count reads only what has committed.</summary>
    private ShopDb Plain()
    {
        var builder = new DbContextOptionsBuilder<ShopDb>();
        ShopDatabase.UseShop(builder, provider, Database.ConnectionString, retry: false);
        return new ShopDb(builder.Options);
    }
}

/// <summary>
/// The PostgreSQL step specs' own collection, with parallelization off, which xUnit runs after every parallel
/// one. The spec that borrows the connection a body gave back has to be that pool's next user: once a neighbour closes
/// the connection with a transaction open, Npgsql hands out another transaction object for it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PooledConnectionAlone
{
    public const string Name = "pooled-connection";
}

[Collection(PooledConnectionAlone.Name)]
public sealed class PostgresStepDbContextSpec(TestDatabases databases) : StepDbContextSpec(DbProvider.Postgres, databases);

public sealed class SqlServerStepDbContextSpec(TestDatabases databases) : StepDbContextSpec(DbProvider.SqlServer, databases);

public sealed class SqliteStepDbContextSpec(TestDatabases databases) : StepDbContextSpec(DbProvider.Sqlite, databases);
