using Acta.EntityFrameworkCore;
using Acta.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

public abstract partial class StepDbContextSpec
{
    [Fact]
    public async Task A_save_and_a_deduplicated_enqueue_replay_the_receipt_before_starting_a_child()
    {
        var key = Unique("receipt");
        var (job, status) = await RunAsync(key, "receipt");
        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(3, await JobsAsync(key));
        var stored = await Host.Jobs.GetStepResultOrDefaultAsync<EnqueueJobResponse>(job, StepOrders.Step, Ct);
        Assert.NotNull(stored);
        Assert.Equal(EnqueueJobAction.Deduplicated, stored.Action);
        Assert.Equal(0, stored.JobId);
        Assert.Null(stored.JobRef.Ledger);
        Assert.NotNull(await Host.Jobs.GetStatusAsync(stored.JobRef, Ct));
    }

    [Theory]
    [InlineData("connection")]
    [InlineData("transaction")]
    [InlineData("number")]
    [InlineData("enqueue")]
    public async Task A_caught_late_context_request_leaves_the_earlier_writes_intact(string first)
    {
        var key = Unique(first);
        StepOrders.Script(key, async step =>
        {
            switch (first)
            {
                case "connection":
                    await StepOrders.InsertNoteAsync(await step.GetDbConnectionAsync(), await step.GetDbTransactionAsync(), key, Ct);
                    break;
                case "transaction":
                    await step.GetDbTransactionAsync();
                    break;
                case "number":
                    await step.NextSequenceAsync(key);
                    break;
                case "enqueue":
                    await step.EnqueueAsync(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key));
                    break;
            }
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => step.GetDbContextAsync<ShopDb>());
            Assert.Contains("Ask for ShopDb first", refusal.Message, StringComparison.Ordinal);
        });

        var (_, status) = await RunAsync(key, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(first == "connection" ? 1 : 0, await NotesAsync(key));
        Assert.Equal(first == "enqueue" ? 1 : 0, await JobsAsync(key));
        Assert.Equal(first == "number" ? 2 : 1, await Host.Jobs.Sequences.NextAsync(key, Ct));
    }

    [Fact]
    public async Task A_context_uses_its_own_Npgsql_enum_mapping_and_plain_commands_share_its_transaction()
    {
        Assert.SkipUnless(provider == DbProvider.Postgres, "PostgreSQL enum mapping requires an Npgsql data source.");
        var key = Unique("mapped");
        StepOrders.Script(key, async step =>
        {
            var db = await step.GetDbContextAsync<MappedDb>();
            var state = await db.Database.SqlQuery<ShopState>($"SELECT {ShopState.Paid} AS \"Value\"").SingleAsync(Ct);
            Assert.Equal(ShopState.Paid, state);
            await StepOrders.InsertNoteAsync(await step.GetDbConnectionAsync(), await step.GetDbTransactionAsync(), key, Ct);
            await step.EnqueueAsync(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, key)), o => o.CorrelationKey(key));
            var audit = await step.GetDbContextAsync<AuditDb>();
            Assert.Equal(1, await audit.Notes.CountAsync(n => n.Text == key, Ct));
        });

        var (_, status) = await RunAsync(key, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await NotesAsync(key));
        Assert.Equal(1, await JobsAsync(key));
    }

    [Fact]
    public async Task An_interceptor_joining_a_second_context_cannot_wait_on_its_own_turn()
    {
        var key = Unique("join");
        StepOrders.Script(key, async step =>
        {
            await step.GetDbContextAsync<ShopDb>();
            await step.GetDbContextAsync<ReentrantDb>();
        });

        var (job, status) = await RunAsync(key, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Failed, status);
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains("wait for itself", StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_detached_context_cannot_write_before_the_commit_check(bool save)
    {
        var key = Unique("detached");
        StepOrders.Script(key, async step =>
        {
            var db = await step.GetDbContextAsync<ShopDb>();
            db.Database.UseTransaction(null);
            if (save)
            {
                db.Notes.Add(new Note { Text = key });
                await db.SaveChangesAsync(Ct);
            }
            else
            {
                await db.Database.ExecuteSqlAsync($"INSERT INTO shop_notes (\"Text\") VALUES ({key})", Ct);
            }
        });

        var (job, status) = await RunAsync(key, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Failed, status);
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e =>
            e.Message?.Contains("Leave the context on its original transaction", StringComparison.Ordinal) == true
        );
        Assert.Equal(0, await NotesAsync(key));
    }

    [Fact]
    public async Task An_equal_context_is_still_an_outside_writer()
    {
        var key = Unique("equal");
        await using (var seed = Plain())
        {
            seed.Notes.Add(new Note { Text = key });
            await seed.SaveChangesAsync(Ct);
        }
        StepOrders.Script(key, async step =>
        {
            var db = await step.GetDbContextAsync<AuditDb>();
            var other = step.Services!.GetRequiredService<AuditDb>();
            Assert.Equal(db, other);
            Assert.NotSame(db, other);
            await other.Notes.Where(n => n.Text == key).ExecuteDeleteAsync(Ct);
        });

        var (job, status) = await RunAsync(key, StepOrders.Scripted);

        Assert.Equal(ActaRunStatus.Failed, status);
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains("was not handed out", StringComparison.Ordinal) == true);
        Assert.Equal(1, await NotesAsync(key));
    }
}
