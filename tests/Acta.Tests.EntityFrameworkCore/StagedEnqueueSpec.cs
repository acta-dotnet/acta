using System.Collections.Concurrent;
using System.Globalization;
using Acta.EntityFrameworkCore;
using Acta.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

public enum Registration
{
    Scoped,
    Pooled,
    Factory,
    WithoutActa,
}

/// <summary>
/// A job staged on a context with <c>db.Enqueue(...)</c> commits with the save's rows and only with them, on one provider.
/// The specs share the run's database and namespace, and every key a spec invents carries its <see cref="TestId"/>.
/// </summary>
public abstract class StagedEnqueueSpec(DbProvider provider, TestDatabases databases) : IAsyncLifetime
{
    private readonly List<ServiceProvider> _containers = [];

    protected string TestId { get; } = Random.Shared.NextInt64(1L << 48).ToString("x12", CultureInfo.InvariantCulture);

    private ShopDatabase Database => databases.For(provider);

    private IActaTestHost Host => Database.Host;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected string Unique(string name) => name + "-" + TestId;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        foreach (var container in _containers)
        {
            await container.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_row_and_its_job_commit_together_and_the_entity_form_reads_the_generated_key()
    {
        var key = Unique("order");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        Assert.Null(staged.Receipt);
        Assert.Null(staged.Ref);

        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(EnqueueJobAction.Inserted, staged.Receipt?.Action);
        Assert.Equal(staged.Receipt?.JobRef, staged.Ref);
        Assert.NotEqual(0, order.Id);
        Assert.Equal(order.Id, (await Host.Jobs.GetInputAsync<SendInvoice>(staged.Receipt!.JobRef, Ct)).OrderId);
    }

    [Fact]
    public async Task Bare_input_and_entity_input_commit_with_their_rows_under_UseActa()
    {
        var key = Unique("bare-staged");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var fromEntity = db.Enqueue(order, o => new SendInvoice(o.Id, o.Number), o => o.CorrelationKey(key));
        var direct = db.Enqueue(new SendInvoice(42, key), o => o.CorrelationKey(key));

        await db.SaveChangesAsync(Ct);

        Assert.NotEqual(0, order.Id);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(2, await JobsAsync(key));
        Assert.NotNull(fromEntity.Receipt);
        Assert.NotNull(direct.Receipt);
        Assert.Equal(order.Id, (await Host.Jobs.GetInputAsync<SendInvoice>(fromEntity.Receipt, Ct)).OrderId);
        Assert.Equal(42, (await Host.Jobs.GetInputAsync<SendInvoice>(direct.Receipt, Ct)).OrderId);
    }

    [Fact]
    public async Task A_number_taken_on_the_contexts_transaction_is_stored_with_the_row_or_given_back()
    {
        var name = Unique("invoice");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();

        foreach (var commit in (bool[])[false, true])
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            var number = await db.NextSequenceAsync(name, Ct);
            db.Orders.Add(new Order { Number = $"{name}-{number}" });
            await db.SaveChangesAsync(Ct);
            await (commit ? transaction.CommitAsync(Ct) : transaction.RollbackAsync(Ct));
            db.ChangeTracker.Clear();
        }

        Assert.Equal(1, await OrdersAsync(name + "-1"));
        Assert.Equal(2, await Host.Jobs.Sequences.NextAsync(name, Ct));
    }

    [Theory]
    [InlineData(Registration.Scoped, "has no open transaction")]
    [InlineData(Registration.WithoutActa, "is not registered with UseActa()")]
    public async Task A_number_is_refused_on_a_context_that_could_not_store_it_with_the_row(Registration registration, string reason)
    {
        var name = Unique("invoice");
        await using var scope = Container(registration).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => db.NextSequenceAsync(name, Ct));

        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.Equal(1, await Host.Jobs.Sequences.NextAsync(name, Ct));
    }

    [Fact]
    public async Task A_failed_save_leaves_no_job()
    {
        var container = Container();
        var key = Unique("taken");
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            db.Orders.Add(new Order { Number = key });
            await db.SaveChangesAsync(Ct);
        }
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            db.Orders.Add(new Order { Number = key + "-other" });
            db.Orders.Add(new Order { Number = key });
            db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, key)), o => o.CorrelationKey(key));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }

        Assert.Equal(0, await JobsAsync(key));
        Assert.Equal(0, await OrdersAsync(key + "-other"));
    }

    [Fact]
    public async Task A_refused_enqueue_takes_the_rows_of_its_save_with_it()
    {
        var key = Unique("refused");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        db.Orders.Add(new Order { Number = key });
        db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, key)), o =>
            o.CorrelationKey(key).TenantName(Unique("no-tenant"))
        );

        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync(Ct));

        Assert.Equal(0, await OrdersAsync(key));
        Assert.Equal(0, await JobsAsync(key));
    }

    [Fact]
    public async Task A_save_retried_after_its_jobs_were_written_enqueues_once_with_the_last_attempts_key()
    {
        var faults = new Faults(provider);
        var key = Unique("retried");
        await using var scope = Container(retry: true, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        faults.FailBeforeCommitOnce();

        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, faults.Begun);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(order.Id, (await Host.Jobs.GetInputAsync<SendInvoice>(staged.Receipt!.JobRef, Ct)).OrderId);
    }

    [Fact]
    public async Task A_save_retried_after_a_failed_insert_enqueues_once()
    {
        var faults = new Faults(provider);
        var key = Unique("insert");
        await using var scope = Container(retry: true, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        faults.FailOnOrderInsertOnce();

        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, faults.Begun);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_with_nothing_but_staged_jobs_enqueues_them_in_a_transaction_of_their_own(bool retry)
    {
        var faults = new Faults(provider);
        var key = Unique("alone");
        await using var scope = Container(retry: retry, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(7, key)), o => o.CorrelationKey(key));

        Assert.Equal(0, await db.SaveChangesAsync(Ct));
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(1, faults.Begun);
        Assert.NotNull(staged.Receipt);

        Assert.Equal(0, await db.SaveChangesAsync(Ct));
        Assert.Equal(1, await JobsAsync(key));
    }

    [Fact]
    public async Task A_one_statement_save_with_a_staged_job_runs_in_one_transaction_and_only_then()
    {
        var faults = new Faults(provider);
        var container = Container(configure: o => o.AddInterceptors(faults));
        var key = Unique("single");
        await using var scope = container.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, faults.Begun);
        Assert.Equal(AutoTransactionBehavior.WhenNeeded, db.Database.AutoTransactionBehavior);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));

        // The one row and the job are one unit: a refused enqueue takes the row with it.
        var refused = Unique("single-refused");
        db.Orders.Add(new Order { Number = refused });
        db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, refused)), o => o.TenantName(Unique("no-tenant")));
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync(Ct));
        Assert.Equal(0, await OrdersAsync(refused));

        // A save with no staged job keeps EF Core's own choice: no transaction for one statement.
        var before = faults.Begun;
        await using var other = container.CreateAsyncScope();
        var plain = other.ServiceProvider.GetRequiredService<ShopDb>();
        plain.Orders.Add(new Order { Number = Unique("single-plain") });
        await plain.SaveChangesAsync(Ct);
        Assert.Equal(before, faults.Begun);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_staged_job_joins_the_application_transaction_and_commits_with_it(bool retry)
    {
        var key = Unique("joined");
        await using var scope = Container(retry: retry).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        StagedJob? staged = null;
        // EF Core's rule under a retrying strategy: the application's transaction runs inside the strategy.
        await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async ct =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(ct);
                    db.Orders.Add(order);
                    staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
                    await db.SaveChangesAsync(ct);
                    Assert.NotNull(staged.Receipt);
                    Assert.Equal(0, await JobsAsync(key));
                    Assert.Equal(0, await OrdersAsync(key));
                    await transaction.CommitAsync(ct);
                },
                Ct
            );

        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(order.Id, (await Host.Jobs.GetInputAsync<SendInvoice>(staged!.Receipt!.JobRef, Ct)).OrderId);
    }

    [Fact]
    public async Task A_rolled_back_application_transaction_leaves_no_job_and_wakes_no_worker()
    {
        var wakeup = new RecordingWakeup();
        var key = Unique("rolled-back");
        await using var scope = Container(wakeup: wakeup).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var order = new Order { Number = key };
            db.Orders.Add(order);
            db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
            await db.SaveChangesAsync(Ct);
            await transaction.RollbackAsync(Ct);
        }

        // The wake waits for the transaction the jobs joined, not for the context's next commit.
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            await transaction.CommitAsync(Ct);
        }

        Assert.Equal(0, await OrdersAsync(key));
        Assert.Equal(0, await JobsAsync(key));
        Assert.Equal(0, wakeup.Wakes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rollback_to_a_savepoint_is_refused_once_a_save_wrote_staged_jobs_into_the_transaction(bool synchronous)
    {
        var key = Unique("savepoint");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await transaction.CreateSavepointAsync("before", Ct);
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        await db.SaveChangesAsync(Ct);

        var refused = synchronous
            ? Assert.Throws<InvalidOperationException>(() => transaction.RollbackToSavepoint("before"))
            : await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.RollbackToSavepointAsync("before", Ct));

        Assert.Contains("Roll the whole transaction back", refused.Message, StringComparison.Ordinal);
        // The refusal left the transaction whole: it commits the row and the job the rollback would have undone.
        await transaction.CommitAsync(Ct);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
    }

    [Fact]
    public async Task A_rollback_to_a_savepoint_is_still_refused_after_a_later_save_was_cancelled()
    {
        var key = Unique("savepoint-cancelled");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await transaction.CreateSavepointAsync("before", Ct);
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        await db.SaveChangesAsync(Ct);
        db.Notes.Add(new Note { Text = key });
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(cancelled.Token));

        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.RollbackToSavepointAsync("before", Ct));
    }

    // EF Core takes a failed save back to a savepoint of its own, made as that save began, after the jobs.
    [Fact]
    public async Task A_save_that_fails_in_a_transaction_holding_staged_jobs_reports_its_own_failure()
    {
        var key = Unique("savepoint-own");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        await db.SaveChangesAsync(Ct);
        var duplicate = new Order { Number = key };
        db.Orders.Add(duplicate);

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));

        db.Entry(duplicate).State = EntityState.Detached;
        await transaction.CommitAsync(Ct);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_that_only_updates_or_deletes_a_row_commits_its_job_with_it(bool delete)
    {
        var key = Unique("changed");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        await db.SaveChangesAsync(Ct);
        if (delete)
        {
            db.Orders.Remove(order);
        }
        else
        {
            order.Number = key + "-renamed";
        }
        var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(order.Id, key)), o => o.CorrelationKey(key));

        await db.SaveChangesAsync(Ct);

        Assert.Equal(delete ? 0 : 1, await OrdersAsync(key + "-renamed"));
        Assert.Equal(delete ? 0 : 1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
        Assert.NotNull(staged.Receipt);
    }

    // A sibling registered before UseActa decides first, and a save it suppressed writes nothing, jobs included.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_save_a_sibling_suppressed_keeps_its_jobs_staged_for_the_next_save(bool rows, bool joined)
    {
        var sibling = new Sibling { Suppress = true };
        var wakeup = new RecordingWakeup();
        var key = Unique("suppressed");
        await using var scope = Container(Registration.WithoutActa, configure: o => o.AddInterceptors(sibling).UseActa(), wakeup: wakeup)
            .CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        var staged = Stage(db, order, key, rows);

        await SaveAsync(db, joined);

        Assert.Null(staged.Receipt);
        Assert.Equal(0, await JobsAsync(key));
        Assert.Equal(0, wakeup.Wakes);

        sibling.Suppress = false;
        await SaveAsync(db, joined);

        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(rows ? 1 : 0, await OrdersAsync(key));
        Assert.Equal(rows ? order.Id : 7, (await Host.Jobs.GetInputAsync<SendInvoice>(staged.Receipt!.JobRef, Ct)).OrderId);
    }

    // A completion hook registered before UseActa that begins a transaction leaves the jobs its save committed written once.
    [Fact]
    public async Task A_completion_hook_that_begins_a_transaction_leaves_the_jobs_written_once()
    {
        var sibling = new Sibling { BeginOnSaved = true };
        var key = Unique("begun-after");
        await using var scope = Container(Registration.WithoutActa, configure: o => o.AddInterceptors(sibling).UseActa())
            .CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var staged = Stage(db, new Order { Number = key }, key, rows: true);

        await db.SaveChangesAsync(Ct);
        await db.Database.CommitTransactionAsync(Ct);

        Assert.NotNull(staged.Receipt);
        Assert.Equal(1, await JobsAsync(key));
    }

    // A completion hook registered before UseActa that throws after the commit leaves the committed jobs accepted.
    [Fact]
    public async Task A_completion_hook_that_throws_after_the_commit_leaves_the_jobs_accepted()
    {
        var sibling = new Sibling { ThrowOnSaved = true };
        var key = Unique("thrown-after");
        await using var scope = Container(Registration.WithoutActa, configure: o => o.AddInterceptors(sibling).UseActa())
            .CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var staged = Stage(db, new Order { Number = key }, key, rows: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));

        Assert.NotNull(staged.Receipt);
        Assert.Equal(1, await JobsAsync(key));
    }

    // A completion hook registered before UseActa that changes the result does not change what a jobs-only save writes.
    [Fact]
    public async Task A_jobs_only_save_whose_result_a_completion_hook_changes_writes_its_jobs()
    {
        var sibling = new Sibling { SavedResult = 1 };
        var key = Unique("result-changed");
        await using var scope = Container(Registration.WithoutActa, configure: o => o.AddInterceptors(sibling).UseActa())
            .CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var staged = Stage(db, new Order { Number = key }, key, rows: false);

        await db.SaveChangesAsync(Ct);

        Assert.NotNull(staged.Receipt);
        Assert.Equal(1, await JobsAsync(key));
    }

    // A sibling registered after UseActa can still refuse the save, and no other commit takes its jobs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_a_later_sibling_refused_keeps_its_jobs_staged_for_the_next_save(bool rows)
    {
        var sibling = new Sibling { Refuse = true };
        var wakeup = new RecordingWakeup();
        var key = Unique("refused-later");
        await using var scope = Container(configure: o => o.AddInterceptors(sibling), wakeup: wakeup).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        var staged = Stage(db, order, key, rows);

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            _ = await db.Notes.AnyAsync(n => n.Text == key, Ct);
            await transaction.CommitAsync(Ct);
        }

        Assert.Null(staged.Receipt);
        Assert.Equal(0, await JobsAsync(key));
        Assert.Equal(0, wakeup.Wakes);

        sibling.Refuse = false;
        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(rows ? 1 : 0, await OrdersAsync(key));
        Assert.Equal(rows ? order.Id : 7, (await Host.Jobs.GetInputAsync<SendInvoice>(staged.Receipt!.JobRef, Ct)).OrderId);
    }

    [Fact]
    public async Task Enqueue_on_a_context_without_UseActa_throws_at_the_call_and_names_the_line()
    {
        await using var scope = Container(Registration.WithoutActa).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();

        var e = Assert.Throws<InvalidOperationException>(() => db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, "x"))));

        Assert.Contains("ShopDb is not registered for Acta", e.Message, StringComparison.Ordinal);
        Assert.Contains(".UseActa()", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enqueue_on_a_context_built_outside_the_container_throws_at_the_call_and_names_the_registration()
    {
        var builder = new DbContextOptionsBuilder<ShopDb>();
        ShopDatabase.UseShop(builder, provider, Database.ConnectionString, retry: false).UseActa();
        await using var db = new ShopDb(builder.Options);

        var e = Assert.Throws<InvalidOperationException>(() => db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, "x"))));

        Assert.Contains("AddDbContext", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UseActa_twice_writes_each_staged_job_once()
    {
        var key = Unique("twice");
        await using var scope = Container(configure: o => o.UseActa()).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));

        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, await JobsAsync(key));
    }

    [Fact]
    public async Task A_pooled_context_carries_no_staged_job_into_its_next_rental()
    {
        var container = Container(Registration.Pooled);
        var failed = Unique("pool-failed");
        var unsaved = Unique("pool-unsaved");
        var saved = Unique("pool-saved");
        Guid instance;
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            instance = db.ContextId.InstanceId;
            db.Orders.Add(new Order { Number = failed });
            await db.SaveChangesAsync(Ct);
        }
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            Assert.Equal(instance, db.ContextId.InstanceId);
            db.Orders.Add(new Order { Number = failed });
            db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, failed)), o => o.CorrelationKey(failed));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        }
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            Assert.Equal(instance, db.ContextId.InstanceId);
            db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, unsaved)), o => o.CorrelationKey(unsaved));
        }
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            Assert.Equal(instance, db.ContextId.InstanceId);
            var order = new Order { Number = saved };
            db.Orders.Add(order);
            db.Enqueue(order, Invoice, o => o.CorrelationKey(saved));
            await db.SaveChangesAsync(Ct);
            Assert.Equal(0, await db.SaveChangesAsync(Ct));
        }

        Assert.Equal(0, await JobsAsync(failed));
        Assert.Equal(0, await JobsAsync(unsaved));
        Assert.Equal(1, await JobsAsync(saved));
    }

    [Fact]
    public async Task A_synchronous_save_with_staged_jobs_is_refused_and_keeps_them()
    {
        var key = Unique("sync");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));

        var e = Assert.Throws<InvalidOperationException>(() => db.SaveChanges());

        Assert.Contains("SaveChangesAsync", e.Message, StringComparison.Ordinal);
        Assert.Equal(0, await OrdersAsync(key));
        Assert.Equal(0, await JobsAsync(key));
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
        // With nothing staged, the synchronous save works as before.
        db.Orders.Add(new Order { Number = Unique("sync-plain") });
        Assert.Equal(1, db.SaveChanges());
    }

    [Fact]
    public async Task A_cancelled_save_keeps_its_jobs_and_restores_the_transaction_behaviour()
    {
        var faults = new Faults(provider);
        var key = Unique("cancelled");
        await using var scope = Container(configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();

        // Cancelled before the save began.
        var first = new Order { Number = key + "-1" };
        db.Orders.Add(first);
        db.Enqueue(first, Invoice, o => o.CorrelationKey(key));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(new CancellationToken(true)));
        Assert.Equal(AutoTransactionBehavior.WhenNeeded, db.Database.AutoTransactionBehavior);
        await db.SaveChangesAsync(Ct);
        Assert.Equal(1, await OrdersAsync(key + "-1"));
        Assert.Equal(1, await JobsAsync(key));

        // Cancelled after Acta wrote the job, before the commit.
        using var cancel = new CancellationTokenSource();
        var second = new Order { Number = key + "-2" };
        db.Orders.Add(second);
        var staged = db.Enqueue(second, Invoice, o => o.CorrelationKey(key));
        faults.BeforeCommit = () =>
        {
            cancel.Cancel();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(cancel.Token));
        Assert.Null(staged.Receipt);
        Assert.Equal(0, await OrdersAsync(key + "-2"));
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(AutoTransactionBehavior.WhenNeeded, db.Database.AutoTransactionBehavior);

        // The kept job joins the application's transaction and commits with the kept row.
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }
        Assert.Equal(1, await OrdersAsync(key + "-2"));
        Assert.Equal(2, await JobsAsync(key));
        Assert.NotNull(staged.Receipt);
    }

    [Fact]
    public async Task A_worker_is_woken_once_the_job_has_committed()
    {
        var wakeup = new RecordingWakeup();
        var key = Unique("woken");
        await using var scope = Container(wakeup: wakeup).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var committedAtWake = -1;
        wakeup.OnWake = async () => committedAtWake = await JobsAsync(key);
        var order = new Order { Number = key };
        db.Orders.Add(order);
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));

        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, wakeup.Wakes);
        Assert.Equal(1, committedAtWake);

        // Inside the application's transaction the wake waits for the application's commit.
        var joined = Unique("woken-joined");
        committedAtWake = -1;
        wakeup.OnWake = async () => committedAtWake = await JobsAsync(joined);
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, joined)), o => o.CorrelationKey(joined));
            await db.SaveChangesAsync(Ct);
            Assert.Equal(1, wakeup.Wakes);
            await transaction.CommitAsync(Ct);
        }
        Assert.Equal(2, wakeup.Wakes);
        Assert.Equal(1, committedAtWake);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task A_wake_that_fails_after_the_commit_is_logged_and_never_fails_the_save(bool cancelled, bool logging)
    {
        Exception failure = cancelled ? new OperationCanceledException("wake cancelled") : new InvalidOperationException("wake failed");
        var lines = new RecordingLoggerProvider();
        var key = Unique("wake-failed");
        await using var scope = Container(wakeup: new ThrowingWakeup(failure), logging: logging ? lines : null).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));

        await db.SaveChangesAsync(Ct);

        Assert.NotNull(staged.Receipt);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));

        // The application's own commit returns normally too.
        var joined = Unique("wake-failed-joined");
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, joined)), o => o.CorrelationKey(joined));
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
        }
        Assert.Equal(1, await JobsAsync(joined));
        Assert.Equal(logging ? 2 : 0, lines.Lines.Count(l => l is ("Acta.EntityFrameworkCore", LogLevel.Warning)));
    }

    [Fact]
    public async Task On_SQLite_saves_with_staged_jobs_beside_a_running_worker_complete()
    {
        if (provider != DbProvider.Sqlite)
        {
            Assert.Skip("SQLite's one writer is what this proves.");
        }
        const int saves = 5;
        var container = Container();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var committed = new ConcurrentQueue<JobRef>();
        // The worker claims and completes each job while the next save holds the database's one write lock.
        var saving = Task.Run(
            async () =>
            {
                for (var i = 0; i < saves; i++)
                {
                    await using var scope = container.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
                    var order = new Order { Number = Unique($"beside-{i}") };
                    db.Orders.Add(order);
                    var staged = db.Enqueue(order, Invoice);
                    await db.SaveChangesAsync(guard.Token);
                    committed.Enqueue(staged.Receipt!.JobRef);
                }
            },
            guard.Token
        );
        var completed = 0;
        while (completed < saves)
        {
            if (committed.TryDequeue(out var job))
            {
                Assert.Equal(ActaRunStatus.Succeeded, await Host.RunOnceAsync(job, guard.Token));
                completed++;
            }
            else if (saving.IsCompleted)
            {
                await saving;
            }
            else
            {
                await Task.Yield();
            }
        }
        await saving;
    }

    [Fact]
    public async Task A_save_whose_job_carries_a_taken_idempotency_key_commits_its_rows_and_answers_the_existing_job()
    {
        var container = Container();
        var key = Unique("idempotent");
        StagedJob first,
            second;
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            var order = new Order { Number = key + "-1" };
            db.Orders.Add(order);
            first = db.Enqueue(order, Invoice, o => o.IdempotencyKey(key).CorrelationKey(key));
            await db.SaveChangesAsync(Ct);
        }
        await using (var scope = container.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            var order = new Order { Number = key + "-2" };
            db.Orders.Add(order);
            second = db.Enqueue(order, Invoice, o => o.IdempotencyKey(key).CorrelationKey(key));
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(EnqueueJobAction.Inserted, first.Receipt?.Action);
        Assert.Equal(EnqueueJobAction.Deduplicated, second.Receipt?.Action);
        Assert.Equal(first.Receipt!.JobRef, second.Receipt!.JobRef);
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(2, await OrdersAsync(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_commit_that_landed_and_reported_a_failure_is_retried_rows_and_jobs_alike_unless_the_job_has_an_idempotency_key(
        bool idempotencyKey
    )
    {
        var faults = new Faults(provider);
        var key = Unique("unknown-commit");
        await using var scope = Container(retry: true, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        db.Notes.Add(new Note { Text = key });
        var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o =>
        {
            o.CorrelationKey(key);
            if (idempotencyKey)
            {
                o.IdempotencyKey(key);
            }
        });
        faults.FailAfterCommitOnce();

        await db.SaveChangesAsync(Ct);

        Assert.Equal(2, await NotesAsync(key));
        Assert.Equal(idempotencyKey ? 1 : 2, await JobsAsync(key));
        Assert.Equal(idempotencyKey ? EnqueueJobAction.Deduplicated : EnqueueJobAction.Inserted, staged.Receipt?.Action);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task A_failed_step_commits_its_rows_and_jobs_with_the_next_steps_save_only_when_they_share_a_context(
        bool contextPerStep,
        int leaked
    )
    {
        var key = Unique("charge");
        var job = contextPerStep
            ? await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.ChargePerStep(new ChargeOrderPerStep(key)), ct: Ct)
            : await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.ChargeScoped(new ChargeOrder(key)), ct: Ct);

        Assert.Equal(ActaRunStatus.Failed, await Host.RunOnceAsync(job.JobRef, Ct));

        Assert.Equal(1, await OrdersAsync(key + "-released"));
        Assert.Equal(leaked, await OrdersAsync(key + "-charged"));
        Assert.Equal(leaked, await JobsAsync(key));
    }

    // EF Core's pattern for a retried transaction: SaveChangesAsync(false) inside it, AcceptAllChanges after it.
    [Fact]
    public async Task A_retried_application_transaction_whose_save_accepts_nothing_enqueues_the_job_once_at_its_commit()
    {
        var faults = new Faults(provider);
        var key = Unique("unaccepted");
        await using var scope = Container(retry: true, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        faults.FailBeforeCommitOnce();

        await db
            .Database.CreateExecutionStrategy()
            .ExecuteAsync(
                async ct =>
                {
                    await using var transaction = await db.Database.BeginTransactionAsync(ct);
                    await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                    Assert.Null(staged.Receipt);
                    await transaction.CommitAsync(ct);
                },
                Ct
            );
        db.ChangeTracker.AcceptAllChanges();

        Assert.Equal(2, faults.Begun);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(order.Id, (await Host.Jobs.GetInputAsync<SendInvoice>(staged.Receipt!.JobRef, Ct)).OrderId);
    }

    // A job staged after the last save and before the commit is not that commit's: the next save writes it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saves_that_accept_nothing_in_one_application_transaction_write_each_job_once_and_its_commit_accepts_them(
        bool synchronous
    )
    {
        var key = Unique(synchronous ? "unaccepted-twice-sync" : "unaccepted-twice");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        StagedJob third;
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var order = new Order { Number = key };
            db.Orders.Add(order);
            var first = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            db.ChangeTracker.AcceptAllChanges();
            var second = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key));
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            Assert.Null(first.Receipt);
            Assert.Null(second.Receipt);
            third = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, key)), o => o.CorrelationKey(key));

            if (synchronous)
            {
                transaction.Commit();
            }
            else
            {
                await transaction.CommitAsync(Ct);
            }

            Assert.NotNull(first.Receipt);
            Assert.NotNull(second.Receipt);
            Assert.NotEqual(first.Receipt.JobRef, second.Receipt.JobRef);
            Assert.Null(third.Receipt);
        }
        Assert.Equal(2, await JobsAsync(key));

        await db.SaveChangesAsync(Ct);

        Assert.NotNull(third.Receipt);
        Assert.Equal(3, await JobsAsync(key));
    }

    [Fact]
    public async Task A_rolled_back_application_transaction_whose_save_accepted_nothing_leaves_the_job_for_the_next_save()
    {
        var key = Unique("unaccepted-rolled-back");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            await transaction.RollbackAsync(Ct);
        }

        await db.SaveChangesAsync(Ct);

        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(1, await JobsAsync(key));
        Assert.Equal(order.Id, (await Host.Jobs.GetInputAsync<SendInvoice>(staged.Receipt!.JobRef, Ct)).OrderId);
    }

    [Fact]
    public void The_package_runs_on_EF_Core_10()
    {
        Assert.Equal(10, typeof(DbContext).Assembly.GetName().Version?.Major);
    }

    private static JobCall<SendInvoice> Invoice(Order order) =>
        EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(order.Id, order.Number));

    /// <summary>Stages the order's invoice beside the order, or alone, built now for order 7.</summary>
    private static StagedJob Stage(ShopDb db, Order order, string key, bool rows)
    {
        if (!rows)
        {
            return db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(7, key)), o => o.CorrelationKey(key));
        }

        db.Orders.Add(order);
        return db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
    }

    /// <summary>Saves, inside a transaction of the application's own when <paramref name="joined"/>.</summary>
    private static async Task SaveAsync(ShopDb db, bool joined)
    {
        if (!joined)
        {
            await db.SaveChangesAsync(Ct);
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await db.SaveChangesAsync(Ct);
        await transaction.CommitAsync(Ct);
    }

    /// <summary>
    /// The application's container for one spec: the shared host's <see cref="IJobs"/>, a wake transport, and the shop
    /// context registered the way the spec names.
    /// </summary>
    private ServiceProvider Container(
        Registration registration = Registration.Scoped,
        bool retry = false,
        Action<DbContextOptionsBuilder>? configure = null,
        IWorkerWakeup? wakeup = null,
        ILoggerProvider? logging = null
    )
    {
        var database = Database;
        void Options(DbContextOptionsBuilder o)
        {
            ShopDatabase.UseShop(o, provider, database.ConnectionString, retry);
            if (registration != Registration.WithoutActa)
            {
                o.UseActa();
            }
            configure?.Invoke(o);
        }
        var services = new ServiceCollection();
        services.AddSingleton(database.Host.Jobs);
        services.AddSingleton(wakeup ?? database.Host.Services.GetRequiredService<IWorkerWakeup>());
        if (logging is not null)
        {
            services.AddLogging(b => b.AddProvider(logging));
        }
        _ = registration switch
        {
            Registration.Pooled => services.AddDbContextPool<ShopDb>(Options),
            Registration.Factory => services.AddDbContextFactory<ShopDb>(Options),
            _ => services.AddDbContext<ShopDb>(Options),
        };
        var container = services.BuildServiceProvider(validateScopes: true);
        _containers.Add(container);
        return container;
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

public sealed class PostgresStagedEnqueueSpec(TestDatabases databases) : StagedEnqueueSpec(DbProvider.Postgres, databases);

public sealed class SqlServerStagedEnqueueSpec(TestDatabases databases) : StagedEnqueueSpec(DbProvider.SqlServer, databases);

public sealed class SqliteStagedEnqueueSpec(TestDatabases databases) : StagedEnqueueSpec(DbProvider.Sqlite, databases);
