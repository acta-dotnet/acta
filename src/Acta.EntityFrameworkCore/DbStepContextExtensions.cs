using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// The EF Core contexts of a database step: <c>step.Db&lt;ShopDb&gt;()</c> hands the body a context on the step's
/// transaction, so what the body saves is stored with the step's record or not at all. The body saves before it returns
/// and never disposes the context. A context registered with <c>UseActa()</c> that the step did not hand out refuses to
/// save inside the body.
/// </summary>
public static class DbStepContextExtensions
{
    /// <summary>
    /// The step's context of this type: a new one from the registered options, the same on every call in this run of
    /// the body, and disposed with the step. The first context asked for begins the step's transaction on its own
    /// connection, and a later one joins it. The context is registered with <c>UseActa()</c>, for the ledger's database.
    /// </summary>
    public static TContext Db<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContext>(
        this DbStepContext step
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.Handed.TryGetValue(typeof(TContext), out var handed))
        {
            return (TContext)handed;
        }

        var name = typeof(TContext).Name;
        var services = step.Services
            ?? throw new InvalidOperationException($"step.Db<{name}>() needs a job that a worker runs: this step has no services.");
        var registered = services.GetService<DbContextOptions<TContext>>()
            ?? throw new InvalidOperationException(
                $"{name} is not registered beside AddActa(...): add services.AddDbContext<{name}>(o => ... .UseActa())."
            );
        if (ActaSaveInterceptor.Find(registered) is not { Outbox: null })
        {
            throw new InvalidOperationException(
                $"{name} is not registered with UseActa(), which a database step needs: add .UseActa() to its options "
                    + "where the context is registered."
            );
        }

        // The step's own instance, never one a pool rents out, and with no retry of its own: a retrying strategy refuses
        // a transaction it did not begin, and the job's retry is what runs the step again.
        var options =
            (DbContextOptions<TContext>)
                registered.WithExtension(
                    RelationalOptionsExtension
                        .Extract(registered)
                        .WithExecutionStrategyFactory(static dependencies => new NonRetryingExecutionStrategy(dependencies))
                );
        var db = ActivatorUtilities.CreateInstance<TContext>(services, options);
        try
        {
            RefuseAnotherDatabase(services, db, name);
            if (step.Opened is { } open)
            {
                db.Database.SetDbConnection(open.Connection);
                db.Database.UseTransaction(open);
            }
            else
            {
                step.Adopt(db.Database.BeginTransaction().GetDbTransaction());
            }
        }
        catch
        {
            db.Dispose();
            throw;
        }

        step.Handed[typeof(TContext)] = db;
        step.Refusals.Add(() => Unsaved(db, name));
        db.SavingChanges += RefuseKeptChanges;
        // Every failed or cancelled save raises this, a concurrency conflict included. The transaction may hold part of
        // the save, so this run of the body cannot commit, whatever the body does with the exception.
        db.SaveChangesFailed += (_, _) =>
            step.Spoiled ??=
                $"a save of {name} failed inside its body and the body went on, while the step's transaction may hold "
                + "part of that save. Let the exception leave the body";
        return db;
    }

    /// <summary>
    /// Refuses a context whose connection string names another server or database than the ledger's, each read as its
    /// provider reads an unopened connection's string. What such a context saved would commit where the step's record
    /// is not, or with a record in a ledger that is not the job's.
    /// </summary>
    private static void RefuseAnotherDatabase(IServiceProvider services, DbContext db, string name)
    {
        using var ledger = services
            .GetRequiredService<ISqlDialect>()
            .CreateCallerConnection(services.GetRequiredService<SqlProviderOptions>().ConnectionString);
        var own = db.Database.GetDbConnection();
        if (
            !string.Equals(own.DataSource, ledger.DataSource, StringComparison.Ordinal)
            || !string.Equals(own.Database, ledger.Database, StringComparison.Ordinal)
        )
        {
            throw new InvalidOperationException(
                $"{name} is configured for database '{own.Database}' on '{own.DataSource}', and this job's ledger is database "
                    + $"'{ledger.Database}' on '{ledger.DataSource}'. A database step writes to the ledger's own database: write "
                    + $"the server and the database in {name}'s connection string as the ledger's connection string has them."
            );
        }
    }

    /// <summary>Why the step cannot commit for this context, or null: what the body left unsaved, or a context it disposed.</summary>
    private static string? Unsaved(DbContext db, string name)
    {
        try
        {
            db.ChangeTracker.DetectChanges();
            return db.ChangeTracker.HasChanges()
                    ? $"{name} has changes its body did not save; call SaveChangesAsync before the body returns"
                : ActaSaveInterceptor.StagedCount(db) > 0
                    ? $"{name} has staged jobs its body did not save; call SaveChangesAsync before the body returns"
                : null;
        }
        catch (ObjectDisposedException)
        {
            return $"its body disposed {name}, which the step disposes itself; use the context step.Db hands out without a using";
        }
    }

    /// <summary>A save that keeps its changes as unsaved leaves the step unable to tell a missing save by the changes left.</summary>
    private static void RefuseKeptChanges(object? sender, SavingChangesEventArgs e)
    {
        if (!e.AcceptAllChangesOnSuccess)
        {
            throw new InvalidOperationException(
                $"{sender?.GetType().Name}.SaveChangesAsync(false) is refused inside a database step, which tells a missing save "
                    + "by the changes a context still holds. Call SaveChangesAsync()."
            );
        }
    }
}
