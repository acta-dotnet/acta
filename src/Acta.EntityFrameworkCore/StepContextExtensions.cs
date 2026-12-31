using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// The EF Core contexts a step uses. <c>await step.GetDbContextAsync&lt;ShopDb&gt;()</c> hands the body a context
/// on the step's transaction, so what the body writes through it is stored with the step's record or not at all. The body
/// saves before it returns and never disposes the context. A context registered with <c>UseActa()</c> that the step did
/// not hand out refuses writes after the first database ask.
/// </summary>
public static class StepContextExtensions
{
    /// <summary>
    /// Ask for the first context before any other database call. Its connection supplies the credentials and type
    /// mappings for the whole step. Later context types join its transaction. Each type gets one fresh context
    /// from options registered with <c>UseActa()</c> for the ledger's database. Save changes before returning.
    /// Acta owns and disposes the context. Do not dispose it, close the connection, commit or roll back.
    /// </summary>
    public static Task<TContext> GetDbContextAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContext
    >(this StepContext step)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.RunAsync(async () =>
        {
            if (step.Context(typeof(TContext)) is TContext existing)
            {
                return existing;
            }

            if (step.Opened is not null && !step.HasContexts)
            {
                throw step.Refuse(
                    $"The step already opened the ledger's connection. Ask for {typeof(TContext).Name} first "
                        + "so the step uses its connection settings and type mappings."
                );
            }

            var name = typeof(TContext).Name;
            var db = Create<TContext>(step);
            try
            {
                var dialect = step.Services!.GetRequiredService<ISqlDialect>();
                using var ledger = dialect.CreateCallerConnection(step.Services!.GetRequiredService<SqlProviderOptions>().ConnectionString);
                var own = db.Database.GetDbConnection();
                if (own.DataSource != ledger.DataSource || own.Database != ledger.Database)
                {
                    throw new InvalidOperationException(
                        $"{name} is configured for database '{own.Database}' on '{own.DataSource}', and this job's ledger is database "
                            + $"'{ledger.Database}' on '{ledger.DataSource}'. Use the same data source and database for both."
                    );
                }
                if (step.Opened is { } transaction)
                {
                    db.Database.SetDbConnection(step.OpenedConnection);
                    await db.Database.UseTransactionAsync(transaction, step.CancellationToken);
                }
                else
                {
                    step.Start((await db.Database.BeginTransactionAsync(step.CancellationToken)).GetDbTransaction());
                }
            }
            catch
            {
                await step.TryDisposeAsync(db);
                throw;
            }

            db.SavingChanges += RefuseKeptChanges;
            step.AddContext(db, () => Unsaved(step, db, name));
            return db;
        });
    }

    internal static ActaSaveInterceptor ForStaging(DbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        var name = db.GetType().Name;
        var interceptor = ActaSaveInterceptor.Find(db.GetService<IDbContextOptions>());
        if (interceptor is null)
        {
            throw new InvalidOperationException(
                $"{name} is not registered for Acta: add .UseActa(), or .UseActaOutbox() to stage outbox rows, to its options "
                    + $"where the context is registered, for example services.AddDbContext<{name}>(o => o.UseNpgsql(connectionString).UseActa())."
            );
        }
        if (interceptor.Outbox is not null)
        {
            RefuseOutbox(db);
        }
        RefuseOutsideStep(interceptor, db, staging: true);
        return interceptor;
    }

    /// <summary>An outbox context's own writes are its database's. Queries may read elsewhere, including SQL indistinguishable from a read.</summary>
    internal static void RefuseOutsideStep(ActaSaveInterceptor interceptor, DbContext? db, bool staging = false)
    {
        if (interceptor.Outbox is not null || db is null || StepContext.Transactional is not { } step)
        {
            return;
        }
        var name = db.GetType().Name;
        if (!step.HandedOut(db))
        {
            var effect = staging
                ? "a job staged on it would be stored apart from the step"
                : "what it writes would commit outside the step's transaction";
            throw new InvalidOperationException(
                $"This {name} was not handed out by step '{step.Name}', so {effect}. Write through await step.GetDbContextAsync<{name}>()."
            );
        }
        if (!ReferenceEquals(db.Database.CurrentTransaction?.GetDbTransaction(), step.Opened))
        {
            throw step.Refuse($"The body took {name} off the step's transaction. Leave the context on its original transaction.");
        }
    }

    /// <summary>
    /// Refuses a job for an outbox after the step's first database ask. Another database stores the row, so the job would
    /// exist whether or not the step commits, and a retry of the step would stage it again.
    /// </summary>
    internal static void RefuseOutbox(DbContext db)
    {
        if (StepContext.Transactional is { } step)
        {
            throw new InvalidOperationException(
                $"{db.GetType().Name} stages its jobs in an outbox, which another database stores: inside step "
                    + $"'{step.Name}' the job would exist whether or not the step commits. Stage it before or after the step, "
                    + "in a step of its own under that step's idempotency key."
            );
        }
    }

    /// <summary>
    /// The step's own instance of the context, checked for the ledger's database: never one a pool rents out, and with
    /// no retry of its own, since a retrying strategy refuses a transaction it did not begin and the job's retry is what
    /// runs the step again.
    /// </summary>
    private static TContext Create<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TContext>(
        StepContext step
    )
        where TContext : DbContext
    {
        var name = typeof(TContext).Name;
        var services = step.Services
            ?? throw new InvalidOperationException(
                $"step.GetDbContextAsync<{name}>() needs a job that a worker runs: this step has no services."
            );
        var registered = services.GetService<DbContextOptions<TContext>>()
            ?? throw step.Refuse($"{name} is not registered beside AddActa(...): add services.AddDbContext<{name}>(o => ... .UseActa()).");
        if (ActaSaveInterceptor.Find(registered) is not { Outbox: null })
        {
            throw step.Refuse(
                $"{name} is not registered with UseActa(), which the step needs. Add .UseActa() to its options "
                    + "where the context is registered."
            );
        }

        var options =
            (DbContextOptions<TContext>)
                registered.WithExtension(
                    RelationalOptionsExtension
                        .Extract(registered)
                        .WithExecutionStrategyFactory(static dependencies => new NonRetryingExecutionStrategy(dependencies))
                );
        return ActivatorUtilities.CreateInstance<TContext>(services, options);
    }

    /// <summary>
    /// Why the step cannot commit for this context, or null: what the body left unsaved, a context it disposed, or one
    /// it took off the step's transaction, whose writes since may have committed apart.
    /// </summary>
    private static string? Unsaved(StepContext step, DbContext db, string name)
    {
        try
        {
            db.ChangeTracker.DetectChanges();
            return db.ChangeTracker.HasChanges()
                    ? $"{name} has changes its body did not save; call SaveChangesAsync before the body returns"
                : ActaSaveInterceptor.StagedCount(db) > 0
                    ? $"{name} has staged jobs its body did not save; call SaveChangesAsync before the body returns"
                : !ReferenceEquals(db.Database.CurrentTransaction?.GetDbTransaction(), step.Opened)
                    ? $"its body took {name} off the step's transaction; leave the context on the transaction the step put it on"
                : null;
        }
        catch (ObjectDisposedException)
        {
            return $"its body disposed {name}, which the step disposes itself; use the context of step.GetDbContextAsync without a using";
        }
    }

    /// <summary>A save that keeps its changes as unsaved leaves the step unable to tell a missing save by the changes left.</summary>
    private static void RefuseKeptChanges(object? sender, SavingChangesEventArgs e)
    {
        if (!e.AcceptAllChangesOnSuccess)
        {
            throw new InvalidOperationException(
                $"{sender?.GetType().Name}.SaveChangesAsync(false) is refused on the step's transaction. Acta detects a missing save "
                    + "by the changes a context still holds. Call SaveChangesAsync()."
            );
        }
    }
}
