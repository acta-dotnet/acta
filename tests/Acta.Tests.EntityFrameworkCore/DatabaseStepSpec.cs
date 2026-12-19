using System.Globalization;
using Acta.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>
/// A context a database step hands out with <c>step.Db&lt;T&gt;()</c> saves on the step's transaction, on one provider:
/// its rows and staged jobs are stored with the step's record or not at all, and a body that would leave the step
/// unable to promise that is refused. Each spec runs <see cref="DbStepOrders"/> once under a number of its own.
/// </summary>
public abstract class DatabaseStepSpec(Provider provider, TestDatabases databases)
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

        var (job, status) = await RunAsync(number, DbStepOrders.Save);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await OrdersAsync(number));
        Assert.Equal(1, await JobsAsync(number));
        Assert.NotEqual(0, await Host.Jobs.GetStepResultOrDefaultAsync<int>(job, DbStepOrders.Step, Ct));
    }

    [Fact]
    public async Task A_body_that_throws_after_its_save_stores_no_row_no_job_and_no_record()
    {
        var number = Unique("thrown");

        var (job, status) = await RunAsync(number, DbStepOrders.SaveThenThrow);

        Assert.Equal(ActaRunStatus.Failed, status);
        Assert.Equal(0, await OrdersAsync(number));
        Assert.Equal(0, await JobsAsync(number));
        Assert.Empty((await Host.Jobs.ListStepsAsync(new ListJobStepsQuery(job), Ct)).Items);
    }

    [Theory]
    [InlineData(DbStepOrders.TwoContexts, ActaRunStatus.Succeeded, 1)]
    [InlineData(DbStepOrders.TwoContextsThenThrow, ActaRunStatus.Failed, 0)]
    public async Task Two_context_types_save_on_the_steps_one_transaction(string mode, ActaRunStatus expected, int stored)
    {
        var number = Unique("two");

        var (_, status) = await RunAsync(number, mode);

        Assert.Equal(expected, status);
        Assert.Equal(stored, await OrdersAsync(number));
        Assert.Equal(stored, await NotesAsync(number));
    }

    [Fact]
    public async Task A_context_asked_for_after_the_steps_connection_joins_its_transaction()
    {
        var number = Unique("joined");

        var (_, status) = await RunAsync(number, DbStepOrders.ConnectionFirst);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await OrdersAsync(number));
        Assert.Equal(1, await NotesAsync(number));
    }

    [Theory]
    [InlineData(DbStepOrders.Pooled)]
    [InlineData(DbStepOrders.Retrying)]
    public async Task A_pooled_registration_and_a_retrying_one_save_on_the_steps_transaction(string mode)
    {
        var number = Unique(mode);

        var (_, status) = await RunAsync(number, mode);

        Assert.Equal(ActaRunStatus.Succeeded, status);
        Assert.Equal(1, await NotesAsync(number));
    }

    [Theory]
    [InlineData(DbStepOrders.UnsavedChange, "has changes its body did not save")]
    [InlineData(DbStepOrders.UnsavedJob, "has staged jobs its body did not save")]
    [InlineData(DbStepOrders.KeptChanges, "SaveChangesAsync(false) is refused inside a database step")]
    [InlineData(DbStepOrders.Injected, "was not handed out by the database step 'place-order'")]
    [InlineData(DbStepOrders.Disposed, "its body disposed ShopDb")]
    [InlineData(DbStepOrders.Plain, "PlainDb is not registered with UseActa()")]
    [InlineData(DbStepOrders.Elsewhere, "ElsewhereDb is configured for database")]
    public async Task A_body_the_step_cannot_commit_for_fails_with_its_reason_and_stores_nothing(string mode, string reason)
    {
        var number = Unique(mode);

        var (job, status) = await RunAsync(number, mode);

        Assert.Equal(ActaRunStatus.Failed, status);
        // A caller's wait carries no failure message: the reason is in the job's events.
        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains(reason, StringComparison.Ordinal) == true);
        Assert.Equal(0, await OrdersAsync(number));
        Assert.Equal(0, await NotesAsync(number));
        Assert.Equal(0, await JobsAsync(number));
    }

    [Theory]
    [InlineData(DbStepOrders.CaughtSave, ActaRunStatus.Retrying, "a save of ShopDb failed inside its body")]
    [InlineData(DbStepOrders.UnsavedChange, ActaRunStatus.Failed, "has changes its body did not save")]
    public async Task With_an_attempt_to_spare_a_caught_failed_save_is_retried_and_an_unsaved_change_is_final(
        string mode,
        ActaRunStatus expected,
        string reason
    )
    {
        var number = Unique(mode);
        var job = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.DbStepOrderSpare(new DbStepOrderWithSpare(number, mode)), ct: Ct);

        Assert.Equal(expected, await Host.RunOnceAsync(job.JobRef, Ct));

        var events = await Host.Jobs.Ledger.ListEventsAsync(new ListEventsQuery(Job: job.JobRef, JobNamespace: Database.Namespace), Ct);
        Assert.Contains(events.Items, e => e.Message?.Contains(reason, StringComparison.Ordinal) == true);
        Assert.Equal(0, await OrdersAsync(number));
    }

    private async Task<(JobRef Job, ActaRunStatus Status)> RunAsync(string number, string mode)
    {
        var job = await Host.Jobs.EnqueueAsync(EntityFrameworkCoreJobs.DbStepOrder(new DbStepOrder(number, mode)), ct: Ct);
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

public sealed class PostgresDatabaseStepSpec(TestDatabases databases) : DatabaseStepSpec(Provider.Postgres, databases);

public sealed class SqlServerDatabaseStepSpec(TestDatabases databases) : DatabaseStepSpec(Provider.SqlServer, databases);

public sealed class SqliteDatabaseStepSpec(TestDatabases databases) : DatabaseStepSpec(Provider.Sqlite, databases);
