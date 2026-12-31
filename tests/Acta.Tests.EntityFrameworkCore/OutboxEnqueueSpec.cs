using System.Globalization;
using System.Text.Json;
using Acta.EntityFrameworkCore;
using Acta.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>
/// A job staged on a context configured with <c>UseActaOutbox</c> is written as an outbox row with the save's rows and
/// only with them, on one provider. A spec's container holds the context alone: staging needs no Acta container. Every
/// row a spec stages carries a correlation key of its own.
/// </summary>
public abstract partial class OutboxEnqueueSpec(DbProvider provider, TestDatabases databases) : IAsyncLifetime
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
    public async Task A_row_lands_with_the_save_under_the_staged_ref_and_the_entity_form_reads_the_generated_key()
    {
        var key = Unique("row");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        Assert.Null(staged.Ref);

        await db.SaveChangesAsync(Ct);

        var row = Assert.Single(await RowsAsync(key));
        Assert.Equal(row.JobRef, staged.Ref?.Value);
        Assert.Null(staged.Receipt);
        Assert.Equal(1, await OrdersAsync(key));
        Assert.NotEqual(0, order.Id);
        Assert.Equal(order.Id, row.Input.OrderId);
    }

    [Fact]
    public async Task Bare_input_and_entity_input_stage_outbox_rows_under_UseActaOutbox()
    {
        var key = Unique("bare-outbox");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var fromEntity = db.Enqueue(order, o => new SendInvoice(o.Id, o.Number), o => o.CorrelationKey(key));
        var direct = db.Enqueue(new SendInvoice(42, key), o => o.CorrelationKey(key));

        await db.SaveChangesAsync(Ct);

        Assert.NotEqual(0, order.Id);
        var rows = await RowsAsync(key);
        Assert.Equal(2, rows.Count);
        var entityRow = Assert.Single(rows, r => r.JobRef == fromEntity.Ref?.Value);
        var directRow = Assert.Single(rows, r => r.JobRef == direct.Ref?.Value);
        Assert.Equal(order.Id, entityRow.Input.OrderId);
        Assert.Equal(42, directRow.Input.OrderId);
    }

    [Fact]
    public async Task Bare_input_of_unsupported_format_is_refused_at_staging_and_stages_nothing()
    {
        var key = Unique("bare-refused");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);

        var direct = Assert.Throws<InvalidOperationException>(() => db.Enqueue(new PackedInvoice(key), o => o.CorrelationKey(key)));
        var fromEntity = Assert.Throws<InvalidOperationException>(() =>
            db.Enqueue(order, o => new PackedInvoice(o.Number), o => o.CorrelationKey(key))
        );
        await db.SaveChangesAsync(Ct);

        Assert.All(new[] { direct, fromEntity }, e => Assert.Contains("as 'packed'", e.Message, StringComparison.Ordinal));
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Empty(await RowsAsync(key));
    }

    [Fact]
    public async Task A_failed_save_writes_no_row_and_the_next_save_writes_the_job_it_kept()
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
            var duplicate = new Order { Number = key };
            db.Orders.Add(new Order { Number = key + "-other" });
            db.Orders.Add(duplicate);
            var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key));

            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));

            Assert.Empty(await RowsAsync(key));
            Assert.Equal(0, await OrdersAsync(key + "-other"));
            Assert.Null(staged.Ref);

            db.Entry(duplicate).State = EntityState.Detached;
            await db.SaveChangesAsync(Ct);

            Assert.Equal(staged.Ref?.Value, Assert.Single(await RowsAsync(key)).JobRef);
            Assert.Equal(1, await OrdersAsync(key + "-other"));
        }
    }

    [Fact]
    public async Task A_save_the_execution_strategy_retried_writes_one_row_under_the_last_attempts_ref()
    {
        var faults = new Faults(provider);
        var key = Unique("retried");
        await using var scope = Container(retry: true, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        List<(int Rows, int Orders, int Committed)> seen = [];
        Func<Task>? read = null;
        read = async () =>
        {
            seen.Add(
                (
                    await CountInsideAsync(db, "acta_outbox", "correlation_key", key),
                    await CountInsideAsync(db, "shop_orders", "\"Number\"", key),
                    (await RowsAsync(key)).Count
                )
            );
            faults.BeforeCommit = read;
        };
        faults.BeforeCommit = read;
        faults.FailBeforeCommitOnce();

        await db.SaveChangesAsync(Ct);

        // Each attempt's transaction held its row beside its order just before its commit, with nothing committed yet: the
        // one that rolled back and the one that committed.
        Assert.Equal(new[] { (1, 1, 0), (1, 1, 0) }, seen);
        Assert.Equal(2, faults.Begun);
        var row = Assert.Single(await RowsAsync(key));
        Assert.Equal(row.JobRef, staged.Ref?.Value);
        Assert.Equal(order.Id, row.Input.OrderId);
        Assert.Equal(1, await OrdersAsync(key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_job_staged_inside_the_application_transaction_commits_and_rolls_back_with_it(bool commit)
    {
        var key = Unique(commit ? "joined" : "rolled-back");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        StagedJob staged;
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var order = new Order { Number = key };
            db.Orders.Add(order);
            staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
            await db.SaveChangesAsync(Ct);
            Assert.NotNull(staged.Ref);
            Assert.Empty(await RowsAsync(key));
            await (commit ? transaction.CommitAsync(Ct) : transaction.RollbackAsync(Ct));
        }

        var rows = await RowsAsync(key);
        Assert.Equal(commit ? 1 : 0, rows.Count);
        Assert.Equal(commit ? 1 : 0, await OrdersAsync(key));
        if (commit)
        {
            Assert.Equal(staged.Ref?.Value, rows[0].JobRef);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_context_configured_with_UseActa_and_UseActaOutbox_is_refused_at_configuration(bool outboxFirst)
    {
        var options = new DbContextOptionsBuilder<ShopDb>();
        ShopDatabase.UseShop(options, provider, Database.ConnectionString, retry: false);

        var e = Assert.Throws<InvalidOperationException>(() =>
            outboxFirst ? options.UseActaOutbox(StageInRunNamespace).UseActa() : options.UseActa().UseActaOutbox(StageInRunNamespace)
        );

        Assert.Contains("ShopDb is configured with both UseActa and UseActaOutbox", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Enqueue_refuses_a_parent_and_an_input_format_the_outbox_does_not_write_and_stages_nothing()
    {
        var key = Unique("refused");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);

        var parent = Assert.Throws<ArgumentException>(() =>
            db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key).ParentJobId(long.MaxValue))
        );
        var built = Assert.Throws<InvalidOperationException>(() =>
            db.Enqueue(EntityFrameworkCoreJobs.SendPackedInvoice(new PackedInvoice(key)), o => o.CorrelationKey(key))
        );
        var fromEntity = Assert.Throws<InvalidOperationException>(() =>
            db.Enqueue(order, o => EntityFrameworkCoreJobs.SendPackedInvoice(new PackedInvoice(o.Number)), o => o.CorrelationKey(key))
        );
        await db.SaveChangesAsync(Ct);

        Assert.Contains("ParentJobId", parent.Message, StringComparison.Ordinal);
        Assert.All(new[] { built, fromEntity }, e => Assert.Contains("as 'packed'", e.Message, StringComparison.Ordinal));
        Assert.Equal(1, await OrdersAsync(key));
        Assert.Empty(await RowsAsync(key));
    }

    // A contract written by hand can leave its namespace blank; the staging refuses it, where the save would only later.
    [Theory]
    [InlineData("", "send-invoice")]
    [InlineData("shop", " ")]
    public async Task Enqueue_refuses_a_call_built_by_hand_with_a_blank_name(string jobNamespace, string jobName)
    {
        var key = Unique("blank");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var call = new JobCall<SendInvoice>(new JobContract(jobNamespace, jobName, JobPayloadFormat.Json), new SendInvoice(0, key));

        var e = Assert.Throws<ArgumentException>(() => db.Enqueue(call, o => o.CorrelationKey(key)));

        Assert.Contains("uninitialized (default)", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_context_built_outside_any_container_stages_its_row()
    {
        var key = Unique("plain");
        var options = new DbContextOptionsBuilder<ShopDb>();
        ShopDatabase.UseShop(options, provider, Database.ConnectionString, retry: false).UseActaOutbox(StageInRunNamespace);
        await using var db = new ShopDb(options.Options);
        var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(7, key)), o => o.CorrelationKey(key));

        Assert.Equal(0, await db.SaveChangesAsync(Ct));

        Assert.Equal(staged.Ref?.Value, Assert.Single(await RowsAsync(key)).JobRef);
    }

    // AddDbContext configures the options once per scope; each scope's context must still share EF Core's services.
    [Fact]
    public async Task Contexts_of_many_scopes_share_one_internal_service_provider()
    {
        var container = Container();
        HashSet<IModelSource> singletons = [];
        for (var i = 0; i < 25; i++)
        {
            await using var scope = container.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
            db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(i, Unique("scope"))));
            singletons.Add(db.GetService<IModelSource>());
        }

        Assert.Single(singletons);
    }

    [Fact]
    public async Task The_relay_carries_a_staged_row_into_the_ledger_and_its_job_runs()
    {
        var key = Unique("relayed");
        await using var scope = Container(table: ShopDatabase.RelayTable).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        db.Orders.Add(order);
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        await db.SaveChangesAsync(Ct);

        var relay = await Host.Jobs.Schedules.TriggerAsync(new ScheduleLookup(Database.Namespace, "sys.outbox", "default"), ct: Ct);
        Assert.Equal(ActaRunStatus.Succeeded, await Host.RunOnceAsync(relay.JobRef!.Value, Ct));

        Assert.Empty(await RowsAsync(key, ShopDatabase.RelayTable));
        Assert.Equal(order.Id, (await Host.Jobs.GetInputAsync<SendInvoice>(staged.Ref!.Value, Ct)).OrderId);
        Assert.Equal(ActaRunStatus.Succeeded, await Host.RunOnceAsync(staged.Ref.Value, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_jobs_only_save_whose_commit_landed_and_reported_a_failure_writes_its_row_once(bool retry)
    {
        var faults = new Faults(provider);
        var key = Unique(retry ? "landed-retried" : "landed");
        await using var scope = Container(retry: retry, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(7, key)), o => o.CorrelationKey(key));
        faults.FailAfterCommitOnce();

        if (retry)
        {
            await db.SaveChangesAsync(Ct);
        }
        else
        {
            await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync(Ct));
        }
        await db.SaveChangesAsync(Ct);

        Assert.Equal(staged.Ref?.Value, Assert.Single(await RowsAsync(key)).JobRef);
    }

    [Fact]
    public async Task A_save_cancelled_after_a_retried_commit_that_landed_answers_the_committed_row()
    {
        var faults = new Faults(provider);
        var key = Unique("landed-cancelled");
        using var cancel = new CancellationTokenSource();
        await using var scope = Container(retry: true, configure: o => o.AddInterceptors(faults)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        db.Notes.Add(new Note { Text = key });
        var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key));
        // The first attempt commits and reports a failure; the retry writes its row and is cancelled before its commit.
        faults.FailAfterCommitOnce();
        faults.BeforeCommit = () =>
        {
            faults.BeforeCommit = () =>
            {
                cancel.Cancel();
                return Task.CompletedTask;
            };
            return Task.CompletedTask;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(cancel.Token));

        Assert.Equal(staged.Ref?.Value, Assert.Single(await RowsAsync(key)).JobRef);
    }

    // A hook registered before Acta that commits the application's transaction and begins another, after a save in it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_completion_hook_that_commits_the_application_transaction_takes_the_jobs_with_it_or_leaves_them_staged(bool rows)
    {
        var sibling = new Sibling();
        var key = Unique(rows ? "swapped" : "swapped-alone");
        await using var scope = Container(before: o => o.AddInterceptors(sibling)).CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        var order = new Order { Number = key };
        await db.Database.BeginTransactionAsync(Ct);
        db.Orders.Add(order);
        if (!rows)
        {
            await db.SaveChangesAsync(Ct);
        }
        var staged = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        sibling.CommitOnSaved = sibling.BeginOnSaved = true;

        if (rows)
        {
            // The save's statements ran in the transaction the hook commits, so the jobs are written at that commit.
            await db.SaveChangesAsync(Ct);
        }
        else
        {
            // A save that wrote nothing else has no statement in it, and the transaction the hook began is another.
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        }
        await db.Database.RollbackTransactionAsync(Ct);

        Assert.Equal(1, await OrdersAsync(key));
        Assert.Equal(rows ? 1 : 0, (await RowsAsync(key)).Count);
        sibling.CommitOnSaved = sibling.BeginOnSaved = false;
        await db.SaveChangesAsync(Ct);
        Assert.Equal(staged.Ref?.Value, Assert.Single(await RowsAsync(key)).JobRef);
    }

    [Fact]
    public async Task Enqueue_stages_a_call_for_its_overridden_namespace_or_the_one_JobNamespace_names()
    {
        var key = Unique("namespace");
        var named = Unique("named");
        var options = new DbContextOptionsBuilder<ShopDb>();
        ShopDatabase.UseShop(options, provider, Database.ConnectionString, retry: false).UseActaOutbox(StageInRunNamespace);
        await using var db = new ShopDb(options.Options);
        var order = new Order { Number = key };
        db.Orders.Add(order);

        var elsewhere = Unique("elsewhere");
        db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, named)), o => o.CorrelationKey(named).JobNamespace(elsewhere));
        db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
        await db.SaveChangesAsync(Ct);

        Assert.Equal(elsewhere, await NamespaceAsync(named));
        Assert.Equal(Database.Namespace, await NamespaceAsync(key));
    }

    [Fact]
    public void UseActa_inside_the_outbox_configuration_is_refused()
    {
        var options = new DbContextOptionsBuilder<ShopDb>();
        ShopDatabase.UseShop(options, provider, Database.ConnectionString, retry: false);

        var e = Assert.Throws<InvalidOperationException>(() =>
            options.UseActaOutbox(outbox =>
            {
                options.UseActa();
                StageInRunNamespace(outbox);
            })
        );

        Assert.Contains("ShopDb is configured with both UseActa and UseActaOutbox", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_context_on_a_connection_of_a_derived_SQLite_type_stages_its_row()
    {
        if (provider != DbProvider.Sqlite)
        {
            Assert.Skip("Only SQLite's connection type is open to derivation.");
        }
        var key = Unique("derived");
        await using var connection = new ShopSqliteConnection(Database.ConnectionString);
        var options = new DbContextOptionsBuilder<ShopDb>().UseSqlite(connection).UseActaOutbox(StageInRunNamespace);
        await using var db = new ShopDb(options.Options);
        var staged = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(7, key)), o => o.CorrelationKey(key));

        await db.SaveChangesAsync(Ct);

        Assert.Equal(staged.Ref?.Value, Assert.Single(await RowsAsync(key)).JobRef);
    }

    // EF Core's pattern for a retried transaction: SaveChangesAsync(false) inside it, AcceptAllChanges after it.
    [Fact]
    public async Task A_retried_application_transaction_whose_save_accepts_nothing_writes_the_row_once_at_its_commit()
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
                    Assert.Null(staged.Ref);
                    await transaction.CommitAsync(ct);
                },
                Ct
            );
        db.ChangeTracker.AcceptAllChanges();

        Assert.Equal(2, faults.Begun);
        Assert.Equal(1, await OrdersAsync(key));
        var row = Assert.Single(await RowsAsync(key));
        Assert.Equal(row.JobRef, staged.Ref?.Value);
        Assert.Equal(order.Id, row.Input.OrderId);
    }

    // A job staged after the last save and before the commit is not that commit's: the next save writes it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saves_that_accept_nothing_in_one_application_transaction_write_each_row_once_and_its_commit_accepts_them(
        bool synchronous
    )
    {
        var key = Unique(synchronous ? "unaccepted-twice-sync" : "unaccepted-twice");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        StagedJob first,
            second,
            third;
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            var order = new Order { Number = key };
            db.Orders.Add(order);
            first = db.Enqueue(order, Invoice, o => o.CorrelationKey(key));
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            db.ChangeTracker.AcceptAllChanges();
            second = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key));
            await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, Ct);
            Assert.Null(first.Ref);
            Assert.Null(second.Ref);
            third = db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(1, key)), o => o.CorrelationKey(key));
            if (synchronous)
            {
                transaction.Commit();
            }
            else
            {
                await transaction.CommitAsync(Ct);
            }
        }

        Assert.Null(third.Ref);
        Assert.Equal(
            (await RowsAsync(key)).Select(r => r.JobRef).Order(),
            new[] { first.Ref!.Value.Value, second.Ref!.Value.Value }.Order()
        );
        await db.SaveChangesAsync(Ct);
        Assert.Equal(3, (await RowsAsync(key)).Count);
        Assert.Contains(third.Ref!.Value.Value, (await RowsAsync(key)).Select(r => r.JobRef));
    }

    [Fact]
    public async Task A_rolled_back_application_transaction_whose_save_accepted_nothing_leaves_the_row_for_the_next_save()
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
        var row = Assert.Single(await RowsAsync(key));
        Assert.Equal(row.JobRef, staged.Ref?.Value);
        Assert.Equal(order.Id, row.Input.OrderId);
    }

    private static JobCall<SendInvoice> Invoice(Order order) =>
        EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(order.Id, order.Number));

    /// <summary>Stages the shop's jobs for the run's namespace, which the host deployed them in.</summary>
    private void StageInRunNamespace(IActaOutboxBuilder outbox) => outbox.OverrideNamespace<EntityFrameworkCoreJobs>(Database.Namespace);

    /// <summary>
    /// The application's container for one spec: the shop context, configured for the outbox, and nothing of Acta's.
    /// <paramref name="before"/> adds what precedes Acta on the options, <paramref name="configure"/> what follows it.
    /// </summary>
    private ServiceProvider Container(
        bool retry = false,
        Action<DbContextOptionsBuilder>? configure = null,
        string? table = null,
        Action<DbContextOptionsBuilder>? before = null
    )
    {
        var database = Database;
        var services = new ServiceCollection();
        services.AddDbContext<ShopDb>(o =>
        {
            ShopDatabase.UseShop(o, provider, database.ConnectionString, retry);
            before?.Invoke(o);
            o.UseActaOutbox(outbox =>
            {
                StageInRunNamespace(outbox);
                outbox.Table = table;
            });
            configure?.Invoke(o);
        });
        var container = services.BuildServiceProvider(validateScopes: true);
        _containers.Add(container);
        return container;
    }

    /// <summary>The committed outbox rows carrying <paramref name="correlationKey"/>, read on a connection of their own.</summary>
    private async Task<List<(Guid JobRef, SendInvoice Input)>> RowsAsync(string correlationKey, string table = "acta_outbox")
    {
        await using var db = Plain();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT job_ref, input FROM {table} WHERE correlation_key = @key";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@key";
        parameter.Value = correlationKey;
        command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        List<(Guid, SendInvoice)> rows = [];
        while (await reader.ReadAsync(Ct))
        {
            var input = JsonSerializer.Deserialize<SendInvoice>(
                reader.GetFieldValue<byte[]>(1),
                JsonJobPayloadSerializer.DefaultJsonOptions
            );
            rows.Add((reader.GetGuid(0), input!));
        }
        return rows;
    }

    /// <summary>The namespace the one committed outbox row carrying <paramref name="correlationKey"/> is staged for.</summary>
    private async Task<string> NamespaceAsync(string correlationKey)
    {
        await using var db = Plain();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT namespace_name FROM acta_outbox WHERE correlation_key = @key";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@key";
        parameter.Value = correlationKey;
        command.Parameters.Add(parameter);
        return Assert.IsType<string>(await command.ExecuteScalarAsync(Ct));
    }

    /// <summary>The rows of <paramref name="table"/> whose <paramref name="column"/> is <paramref name="key"/>, as the context's open transaction sees them.</summary>
    private static async Task<int> CountInsideAsync(ShopDb db, string table, string column, string key)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {column} = @key";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@key";
        parameter.Value = key;
        command.Parameters.Add(parameter);
        return Convert.ToInt32(await command.ExecuteScalarAsync(Ct), CultureInfo.InvariantCulture);
    }

    private async Task<int> OrdersAsync(string prefix)
    {
        await using var db = Plain();
        return await db.Orders.CountAsync(o => o.Number.StartsWith(prefix), Ct);
    }

    /// <summary>A context of its own, without Acta, so a read sees only what has committed.</summary>
    private ShopDb Plain()
    {
        var builder = new DbContextOptionsBuilder<ShopDb>();
        ShopDatabase.UseShop(builder, provider, Database.ConnectionString, retry: false);
        return new ShopDb(builder.Options);
    }
}

/// <summary>An application's own SQLite connection type, which still opens SQLite transactions.</summary>
public sealed class ShopSqliteConnection(string connectionString) : SqliteConnection(connectionString);

public sealed class PostgresOutboxEnqueueSpec(TestDatabases databases) : OutboxEnqueueSpec(DbProvider.Postgres, databases);

public sealed class SqlServerOutboxEnqueueSpec(TestDatabases databases) : OutboxEnqueueSpec(DbProvider.SqlServer, databases);

public sealed class SqliteOutboxEnqueueSpec(TestDatabases databases) : OutboxEnqueueSpec(DbProvider.Sqlite, databases);
