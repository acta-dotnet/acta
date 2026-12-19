using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>What a database step disposes when it ends: the transaction it began, and never one a package began.</summary>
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

    private sealed class CountingTransaction(DbConnection connection) : DbTransaction
    {
        public int Disposals { get; private set; }

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection => connection;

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
