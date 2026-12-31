using Acta.EntityFrameworkCore;
using Acta.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

public abstract partial class OutboxEnqueueSpec
{
    [Theory]
    [InlineData("sync")]
    [InlineData("options")]
    [InlineData("null")]
    [InlineData("number")]
    public async Task A_caught_outbox_refusal_precedes_validation_or_sync_save_and_allows_commit(string mode)
    {
        var key = Unique("outbox");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        if (mode == "sync")
        {
            db.Enqueue(new SendInvoice(0, key), o => o.CorrelationKey(key));
        }
        StepOrders.Script(key, async step =>
        {
            await step.GetDbTransactionAsync();
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                if (mode == "sync")
                {
                    db.SaveChanges();
                }
                else if (mode == "number")
                {
                    await db.NextSequenceAsync("bad/name", Ct);
                }
                else if (mode == "null")
                {
                    db.Enqueue<SendInvoice>(null!);
                }
                else
                {
                    db.Enqueue(new SendInvoice(0, key), _ => throw new ArgumentException());
                }
            });
            var reason = mode == "number" ? "db.NextSequenceAsync needs" : "stages its jobs in an outbox";
            Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
        });
        var job = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.StepOrder(new StepOrder(key, StepOrders.Scripted)), ct: Ct);
        Assert.Equal(ActaRunStatus.Succeeded, await Host.RunOnceAsync(job.JobRef, Ct));
        Assert.Empty(await RowsAsync(key));
    }

    // Another database stores an outbox row, so the step could not take it back.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_job_for_the_outbox_is_refused_after_the_first_database_ask_and_nothing_is_stored(bool stagedBefore)
    {
        var key = Unique("apart");
        await using var scope = Container().CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        db.Orders.Add(new Order { Number = key });
        if (stagedBefore)
        {
            db.Enqueue(new SendInvoice(0, key), o => o.CorrelationKey(key));
        }
        StepOrders.Script(key, async step =>
        {
            await step.GetDbTransactionAsync();
            if (!stagedBefore)
            {
                db.Enqueue(new SendInvoice(0, key), o => o.CorrelationKey(key));
            }
            await db.SaveChangesAsync(Ct);
        });

        var job = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.StepOrder(new StepOrder(key, StepOrders.Scripted)), ct: Ct);

        Assert.Equal(ActaRunStatus.Failed, await Host.RunOnceAsync(job.JobRef, Ct));
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job.JobRef, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains("stages its jobs in an outbox", StringComparison.Ordinal) == true);
        Assert.Empty(await RowsAsync(key));
        Assert.Equal(0, await OrdersAsync(key));
    }
}
