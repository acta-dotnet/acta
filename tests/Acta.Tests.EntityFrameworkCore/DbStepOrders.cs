using System.Collections.Concurrent;
using System.Data.Common;
using Acta.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>The shop's notes under a context type of its own: one type for each way a database step can meet a context.</summary>
public abstract class NotesDb(DbContextOptions options) : DbContext(options)
{
    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Note>(e =>
        {
            e.ToTable("shop_notes");
            e.Property(n => n.Text).HasMaxLength(64);
        });
}

/// <summary>A second context of the ledger's database, registered with <c>UseActa()</c>.</summary>
public sealed class AuditDb(DbContextOptions<AuditDb> options) : NotesDb(options);

/// <summary>Registered in a pool.</summary>
public sealed class PooledDb(DbContextOptions<PooledDb> options) : NotesDb(options);

/// <summary>Registered with a retrying execution strategy.</summary>
public sealed class RetryingDb(DbContextOptions<RetryingDb> options) : NotesDb(options);

/// <summary>Registered without <c>UseActa()</c>.</summary>
public sealed class PlainDb(DbContextOptions<PlainDb> options) : NotesDb(options);

/// <summary>Registered for a database that is not the ledger's.</summary>
public sealed class ElsewhereDb(DbContextOptions<ElsewhereDb> options) : NotesDb(options);

/// <summary>What the database step of <see cref="DbStepOrders"/> does with <paramref name="Number"/>: one of the names on that class.</summary>
public sealed record DbStepOrder(string Number, string Mode);

/// <summary><see cref="DbStepOrder"/> for the job with an attempt to spare, since an input type names one job.</summary>
public sealed record DbStepOrderWithSpare(string Number, string Mode);

/// <summary>
/// One database step, "place-order", whose body saves through the contexts the step hands out in the way the input
/// names. Every row and job it writes carries the input's number, so a spec counts what was stored.
/// </summary>
public sealed class DbStepOrders(ShopDb injected)
{
    public const string Step = "place-order";

    /// <summary>An order and its invoice job on one context; the step returns the order's generated id.</summary>
    public const string Save = "save";

    /// <summary><see cref="Save"/>, and the body throws after its save.</summary>
    public const string SaveThenThrow = "save-then-throw";

    /// <summary>An order on the shop's context and a note on a second context.</summary>
    public const string TwoContexts = "two-contexts";

    /// <summary><see cref="TwoContexts"/>, and the body throws after both saves.</summary>
    public const string TwoContextsThenThrow = "two-contexts-then-throw";

    /// <summary>A note on the step's own connection, then an order on a context asked for after it.</summary>
    public const string ConnectionFirst = "connection-first";

    /// <summary>A saved order the body then edits, with change detection off, and does not save again.</summary>
    public const string UnsavedChange = "unsaved-change";

    /// <summary>A staged job with no save.</summary>
    public const string UnsavedJob = "unsaved-job";

    /// <summary>A second order under the first one's unique number, whose failed save the body catches.</summary>
    public const string CaughtSave = "caught-save";

    /// <summary>A save that keeps its changes: <c>SaveChangesAsync(false)</c>.</summary>
    public const string KeptChanges = "kept-changes";

    /// <summary>A save on the context the handler was injected with.</summary>
    public const string Injected = "injected";

    /// <summary>A context the body disposes itself.</summary>
    public const string Disposed = "disposed";

    /// <summary>
    /// A saved order, after which the body disposes the step's transaction and its connection and awaits what
    /// <see cref="AfterDisposal"/> set for the number.
    /// </summary>
    public const string GivenBack = "given-back";

    /// <summary>A number taken from the step before its context is asked for, and an order that carries it.</summary>
    public const string NumberFirst = "number-first";

    /// <summary>A number taken from the context the step handed out, and an order that carries it.</summary>
    public const string NumberFromContext = "number-from-context";

    /// <summary><see cref="NumberFromContext"/>, and the body throws after its save.</summary>
    public const string NumberThenThrow = "number-then-throw";

    public const string Pooled = "pooled";
    public const string Retrying = "retrying";
    public const string Plain = "plain";
    public const string Elsewhere = "elsewhere";

    private static readonly ConcurrentDictionary<string, Func<DbTransaction, Task>> s_afterDisposal = new();

    /// <summary>What the body of <see cref="GivenBack"/> awaits for <paramref name="number"/>, given the transaction it disposed.</summary>
    public static void AfterDisposal(string number, Func<DbTransaction, Task> then) => s_afterDisposal[number] = then;

    /// <summary>The same step in a job with an attempt to spare, so a spec tells a failed attempt from a failed step.</summary>
    [Job("db-step-order-spare", MaxAttempts = 2, Backoff = "0s")]
    public Task HandleWithSpare(DbStepOrderWithSpare input, JobContext ctx, CancellationToken ct) =>
        Handle(new DbStepOrder(input.Number, input.Mode), ctx, ct);

    [Job("db-step-order", MaxAttempts = 1)]
    public async Task Handle(DbStepOrder input, JobContext ctx, CancellationToken ct)
    {
        var number = input.Number;
        await ctx.RunDbStepAsync(Step, async step =>
        {
            switch (input.Mode)
            {
                case Save or SaveThenThrow:
                {
                    var db = step.Db<ShopDb>();
                    if (!ReferenceEquals(db, step.Db<ShopDb>()))
                    {
                        throw new InvalidOperationException("A second ask made a second context.");
                    }
                    var order = new Order { Number = number };
                    db.Orders.Add(order);
                    db.Enqueue(order, Invoice, o => o.CorrelationKey(number));
                    await db.SaveChangesAsync(ct);
                    return input.Mode == Save ? order.Id : throw new InvalidOperationException("The body throws after its save.");
                }
                case TwoContexts or TwoContextsThenThrow:
                {
                    var shop = step.Db<ShopDb>();
                    var audit = step.Db<AuditDb>();
                    shop.Orders.Add(new Order { Number = number });
                    audit.Notes.Add(new Note { Text = number });
                    await shop.SaveChangesAsync(ct);
                    await audit.SaveChangesAsync(ct);
                    return input.Mode == TwoContexts ? 0 : throw new InvalidOperationException("The body throws after both saves.");
                }
                case NumberFirst or NumberFromContext or NumberThenThrow:
                {
                    var next = input.Mode == NumberFirst ? await step.NextSequenceAsync(number) : 0;
                    var db = step.Db<ShopDb>();
                    next = input.Mode == NumberFirst ? next : await db.NextSequenceAsync(number, ct);
                    db.Orders.Add(new Order { Number = $"{number}-{next}" });
                    await db.SaveChangesAsync(ct);
                    return input.Mode == NumberThenThrow ? throw new InvalidOperationException("The body throws after its save.") : 0;
                }
                case ConnectionFirst:
                {
                    await InsertNoteAsync(step.Connection, step.Transaction, number, ct);
                    var db = step.Db<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(ct);
                    return 0;
                }
                case UnsavedChange:
                {
                    var db = step.Db<ShopDb>();
                    var order = new Order { Number = number };
                    db.Orders.Add(order);
                    await db.SaveChangesAsync(ct);
                    db.ChangeTracker.AutoDetectChangesEnabled = false;
                    order.Number = number + "-edited";
                    return 0;
                }
                case UnsavedJob:
                    step.Db<ShopDb>()
                        .Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, number)), o => o.CorrelationKey(number));
                    return 0;
                case CaughtSave:
                {
                    var db = step.Db<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(ct);
                    db.Orders.Add(new Order { Number = number });
                    try
                    {
                        await db.SaveChangesAsync(ct);
                    }
                    catch (DbUpdateException)
                    {
                        // Nothing is left unsaved, so only the failed save itself can refuse the step.
                        db.ChangeTracker.Clear();
                    }
                    return 0;
                }
                case KeptChanges:
                {
                    var db = step.Db<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                    return 0;
                }
                case Injected:
                    injected.Orders.Add(new Order { Number = number });
                    await injected.SaveChangesAsync(ct);
                    return 0;
                case Disposed:
                {
                    await using var db = step.Db<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(ct);
                    return 0;
                }
                case GivenBack:
                {
                    var db = step.Db<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(ct);
                    var transaction = step.Transaction;
                    await transaction.DisposeAsync();
                    await step.Connection.DisposeAsync();
                    if (s_afterDisposal.TryRemove(number, out var then))
                    {
                        await then(transaction);
                    }
                    return 0;
                }
                case Pooled:
                    return await NoteAsync(step.Db<PooledDb>(), number, ct);
                case Retrying:
                    return await NoteAsync(step.Db<RetryingDb>(), number, ct);
                case Plain:
                    return await NoteAsync(step.Db<PlainDb>(), number, ct);
                case Elsewhere:
                    return await NoteAsync(step.Db<ElsewhereDb>(), number, ct);
                default:
                    throw new ArgumentException($"Unknown mode '{input.Mode}'.", nameof(input));
            }
        });
    }

    private static JobCall<SendInvoice> Invoice(Order order) =>
        EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(order.Id, order.Number));

    private static async Task<int> NoteAsync(NotesDb db, string text, CancellationToken ct)
    {
        db.Notes.Add(new Note { Text = text });
        await db.SaveChangesAsync(ct);
        return 0;
    }

    /// <summary>A note written with a command of the caller's own on <paramref name="transaction"/>.</summary>
    public static async Task InsertNoteAsync(DbConnection connection, DbTransaction transaction, string text, CancellationToken ct)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            connection is SqlConnection
                ? "INSERT INTO dbo.shop_notes ([Text]) VALUES (@text)"
                : "INSERT INTO shop_notes (\"Text\") VALUES (@text)";
        var value = insert.CreateParameter();
        value.ParameterName = "@text";
        value.Value = text;
        insert.Parameters.Add(value);
        await insert.ExecuteNonQueryAsync(ct);
    }
}
