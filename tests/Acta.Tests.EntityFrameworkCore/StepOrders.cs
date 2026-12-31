using System.Collections.Concurrent;
using System.Data.Common;
using Acta.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>The shop's notes under a context type of its own: one type for each way a step can meet a context.</summary>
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
public sealed class AuditDb(DbContextOptions<AuditDb> options) : NotesDb(options)
{
    public override bool Equals(object? obj) => obj is AuditDb;

    public override int GetHashCode() => typeof(AuditDb).GetHashCode();
}

public enum ShopState
{
    Paid,
}

public sealed class MappedDb(DbContextOptions<MappedDb> options) : NotesDb(options);

public sealed class ReentrantDb(DbContextOptions<ReentrantDb> options) : NotesDb(options);

internal sealed class ReenterOnJoin : DbTransactionInterceptor
{
    public override async ValueTask<DbTransaction> TransactionUsedAsync(
        DbConnection connection,
        TransactionEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default
    )
    {
        await StepContext.Transactional!.GetDbContextAsync<ShopDb>().WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        return result;
    }
}

/// <summary>Registered in a pool.</summary>
public sealed class PooledDb(DbContextOptions<PooledDb> options) : NotesDb(options);

/// <summary>Registered with a retrying execution strategy.</summary>
public sealed class RetryingDb(DbContextOptions<RetryingDb> options) : NotesDb(options);

/// <summary>Registered without <c>UseActa()</c>.</summary>
public sealed class PlainDb(DbContextOptions<PlainDb> options) : NotesDb(options);

/// <summary>Registered for a database that is not the ledger's.</summary>
public sealed class ElsewhereDb(DbContextOptions<ElsewhereDb> options) : NotesDb(options);

/// <summary>What the step of <see cref="StepOrders"/> does with <paramref name="Number"/>: one of the names on that class.</summary>
public sealed record StepOrder(string Number, string Mode);

/// <summary><see cref="StepOrder"/> for the job with an attempt to spare, since an input type names one job.</summary>
public sealed record StepOrderWithSpare(string Number, string Mode);

/// <summary>
/// One step, "place-order", whose body saves through the contexts the step hands out in the way the input
/// names. Every row and job it writes carries the input's number, so a spec counts what was stored.
/// </summary>
public sealed class StepOrders(ShopDb injected)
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

    /// <summary>A job staged on the context the handler was injected with, and never saved there.</summary>
    public const string StagedApart = "staged-apart";

    /// <summary>
    /// A saved order, after which the body disposes the step's transaction and its connection and awaits what
    /// <see cref="AfterDisposal"/> set for the number.
    /// </summary>
    public const string GivenBack = "given-back";

    /// <summary>A number taken from the step on the context's transaction, and an order that carries it.</summary>
    public const string NumberFromStep = "number-from-step";

    /// <summary>A number taken from the context the step handed out, and an order that carries it.</summary>
    public const string NumberFromContext = "number-from-context";

    /// <summary><see cref="NumberFromContext"/>, and the body throws after its save.</summary>
    public const string NumberThenThrow = "number-then-throw";

    public const string Pooled = "pooled";
    public const string Retrying = "retrying";
    public const string Plain = "plain";
    public const string Elsewhere = "elsewhere";

    /// <summary>The body <see cref="Script"/> set for the number.</summary>
    public const string Scripted = "scripted";

    private static readonly ConcurrentDictionary<string, Func<StepContext, Task>> s_scripts = new();

    /// <summary>Sets the body of <see cref="Scripted"/> for <paramref name="number"/>.</summary>
    public static void Script(string number, Func<StepContext, Task> body) => s_scripts[number] = body;

    private static readonly ConcurrentDictionary<string, Func<DbTransaction, Task>> s_afterDisposal = new();

    /// <summary>What the body of <see cref="GivenBack"/> awaits for <paramref name="number"/>, given the transaction it disposed.</summary>
    public static void AfterDisposal(string number, Func<DbTransaction, Task> then) => s_afterDisposal[number] = then;

    /// <summary>The same step in a job with an attempt to spare, so a spec tells a failed attempt from a failed step.</summary>
    [Job("step-order-spare", MaxAttempts = 2, Backoff = "0s")]
    public Task HandleWithSpare(StepOrderWithSpare input, JobContext ctx, CancellationToken ct) =>
        Handle(new StepOrder(input.Number, input.Mode), ctx, ct);

    [Job("step-order", MaxAttempts = 1)]
    public async Task Handle(StepOrder input, JobContext ctx, CancellationToken ct)
    {
        var number = input.Number;
        if (input.Mode == "receipt")
        {
            var call = EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, number));
            var receipt = await ctx.RunStepAsync(Step, async step =>
            {
                var db = await step.GetDbContextAsync<ShopDb>();
                db.Enqueue(new SendInvoice(0, number), o => o.CorrelationKey(number));
                await db.SaveChangesAsync(ct);
                void Configure(JobEnqueueOptionsBuilder o) => o.CorrelationKey(number).IdempotencyKey(step.IdempotencyKey);
                await step.EnqueueAsync(call, Configure);
                return await step.EnqueueAsync(call, Configure);
            });
            var replay = await ctx.RunStepAsync<EnqueueJobResponse>(Step, _ => throw new InvalidOperationException("Replayed the body."));
            if (receipt.JobRef != replay.JobRef || replay.JobId != 0 || replay.Action != EnqueueJobAction.Deduplicated)
            {
                throw new InvalidOperationException("Lost the deduplicated receipt.");
            }
            await ctx.EnqueueChildAsync("follow", call, o => o.CorrelationKey(number));
            return;
        }
        await ctx.RunStepAsync(Step, async step =>
        {
            switch (input.Mode)
            {
                case Save or SaveThenThrow:
                {
                    var db = await step.GetDbContextAsync<ShopDb>();
                    if (!ReferenceEquals(db, await step.GetDbContextAsync<ShopDb>()))
                    {
                        throw new InvalidOperationException("A second ask made a second context.");
                    }
                    var order = new Order { Number = number };
                    db.Orders.Add(order);
                    db.Enqueue(order, Invoice, o => o.CorrelationKey(number));
                    await db.SaveChangesAsync(ct);
                    return input.Mode == SaveThenThrow ? throw new InvalidOperationException("The body throws after its save.") : order.Id;
                }
                case TwoContexts or TwoContextsThenThrow:
                {
                    var shop = await step.GetDbContextAsync<ShopDb>();
                    var audit = await step.GetDbContextAsync<AuditDb>();
                    shop.Orders.Add(new Order { Number = number });
                    audit.Notes.Add(new Note { Text = number });
                    await shop.SaveChangesAsync(ct);
                    await audit.SaveChangesAsync(ct);
                    return input.Mode == TwoContextsThenThrow
                        ? throw new InvalidOperationException("The body throws after both saves.")
                        : 0;
                }
                case NumberFromStep or NumberFromContext or NumberThenThrow:
                {
                    var db = await step.GetDbContextAsync<ShopDb>();
                    var next = input.Mode == NumberFromStep ? await step.NextSequenceAsync(number) : await db.NextSequenceAsync(number, ct);
                    db.Orders.Add(new Order { Number = $"{number}-{next}" });
                    await db.SaveChangesAsync(ct);
                    return input.Mode == NumberThenThrow ? throw new InvalidOperationException("The body throws after its save.") : 0;
                }
                case UnsavedChange:
                {
                    var db = await step.GetDbContextAsync<ShopDb>();
                    var order = new Order { Number = number };
                    db.Orders.Add(order);
                    await db.SaveChangesAsync(ct);
                    db.ChangeTracker.AutoDetectChangesEnabled = false;
                    order.Number = number + "-edited";
                    return 0;
                }
                case UnsavedJob:
                    (await step.GetDbContextAsync<ShopDb>()).Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, number)), o =>
                        o.CorrelationKey(number)
                    );
                    return 0;
                case CaughtSave:
                {
                    var db = await step.GetDbContextAsync<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(ct);
                    db.Orders.Add(new Order { Number = number });
                    try
                    {
                        await db.SaveChangesAsync(ct);
                    }
                    catch (DbUpdateException)
                    {
                        db.ChangeTracker.Clear();
                    }
                    return 0;
                }
                case KeptChanges:
                {
                    var db = await step.GetDbContextAsync<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                    return 0;
                }
                case StagedApart:
                    await step.GetDbContextAsync<ShopDb>();
                    injected.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, number)));
                    return 0;
                case Injected:
                    await step.GetDbContextAsync<ShopDb>();
                    injected.Orders.Add(new Order { Number = number });
                    await injected.SaveChangesAsync(ct);
                    return 0;
                case Disposed:
                {
                    // What a using would do, which no longer builds (ACTA0164).
                    var db = await step.GetDbContextAsync<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(ct);
                    await db.DisposeAsync();
                    return 0;
                }
                case GivenBack:
                {
                    var db = await step.GetDbContextAsync<ShopDb>();
                    db.Orders.Add(new Order { Number = number });
                    await db.SaveChangesAsync(ct);
                    var connection = await step.GetDbConnectionAsync();
                    var transaction = await step.GetDbTransactionAsync();
                    await transaction.DisposeAsync();
                    await connection.DisposeAsync();
                    if (s_afterDisposal.TryRemove(number, out var then))
                    {
                        await then(transaction);
                    }
                    return 0;
                }
                case Scripted:
                    await s_scripts[number](step);
                    return 7;
                case Pooled:
                    return await NoteAsync(await step.GetDbContextAsync<PooledDb>(), number, ct);
                case Retrying:
                    return await NoteAsync(await step.GetDbContextAsync<RetryingDb>(), number, ct);
                case Plain:
                    return await NoteAsync(await step.GetDbContextAsync<PlainDb>(), number, ct);
                case Elsewhere:
                    return await NoteAsync(await step.GetDbContextAsync<ElsewhereDb>(), number, ct);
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
