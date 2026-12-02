using Acta;
using Acta.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

[assembly: JobNamespace("entity-framework-core")]

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>A row with a database-generated key and a natural unique key.</summary>
public sealed class Order
{
    public int Id { get; set; }

    public string Number { get; set; } = "";
}

/// <summary>A row with only a database-generated key, which a repeated insert doubles.</summary>
public sealed class Note
{
    public int Id { get; set; }

    public string Text { get; set; } = "";
}

/// <summary>The application's context; <see cref="ShopTables"/> creates its tables.</summary>
public sealed class ShopDb(DbContextOptions<ShopDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(e =>
        {
            e.ToTable("shop_orders");
            e.Property(o => o.Number).HasMaxLength(64);
            e.HasIndex(o => o.Number).IsUnique();
        });
        modelBuilder.Entity<Note>(e =>
        {
            e.ToTable("shop_notes");
            e.Property(n => n.Text).HasMaxLength(64);
        });
    }
}

public sealed record SendInvoice(int OrderId, string Number);

public static class InvoiceJob
{
    [Job("send-invoice")]
    public static void Handle(SendInvoice input) => _ = input;
}

public sealed record PackedInvoice(string Number);

/// <summary>A job whose input travels in a format of the application's own, which the outbox does not write.</summary>
public static class PackedInvoiceJob
{
    [Job("send-packed-invoice", InputFormat = "packed")]
    public static void Handle(PackedInvoice input) => _ = input;
}

/// <summary>The application's own format: JSON under another id.</summary>
[JobPayloadFormatDeclaration(130, "packed")]
public sealed class PackedSerializer : IJobPayloadSerializer
{
    public JobPayloadFormat Format { get; } = JobPayloadFormat.Custom(130, "packed");

    public JobPayload Serialize<T>(T value) =>
        JobPayload.FromBytes(Format, JsonJobPayloadSerializer.Default.Serialize(value).Data.ToArray());

    public T Deserialize<T>(JobPayload payload) =>
        JsonJobPayloadSerializer.Default.Deserialize<T>(JobPayload.FromBytes(JobPayloadFormat.Json, payload.Data.ToArray()));
}

public sealed record ChargeOrder(string Number);

public sealed record ChargeOrderPerStep(string Number);

/// <summary>
/// The guide's compensation shape: the charge step adds its row and stages its invoice, then fails before its own save,
/// and the compensating step saves a row of its own.
/// </summary>
internal static class ChargeSteps
{
    public static async Task RunAsync(string number, JobContext ctx, Func<ShopDb> contextForStep, CancellationToken ct)
    {
        try
        {
            await ctx.RunStepAsync("charge-card", step =>
            {
                var db = contextForStep();
                db.Orders.Add(new Order { Number = number + "-charged" });
                db.Enqueue(EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(0, number)), o => o.CorrelationKey(number));
                throw new InvalidOperationException("card declined");
            });
        }
        catch (Exception ex) when (ctx.EndsJob(ex))
        {
            await ctx.RunStepAsync("release-stock", async step =>
            {
                var db = contextForStep();
                db.Orders.Add(new Order { Number = number + "-released" });
                await db.SaveChangesAsync(ct);
            });
            throw;
        }
    }
}

/// <summary>One scoped context for the whole attempt, injected into the handler.</summary>
public sealed class ChargeWithScopedContext(ShopDb db)
{
    [Job("charge-scoped", MaxAttempts = 1)]
    public Task Handle(ChargeOrder input, JobContext ctx, CancellationToken ct) => ChargeSteps.RunAsync(input.Number, ctx, () => db, ct);
}

/// <summary>A context of its own for each step, from the factory.</summary>
public sealed class ChargeWithContextPerStep(IDbContextFactory<ShopDb> factory)
{
    [Job("charge-per-step", MaxAttempts = 1)]
    public async Task Handle(ChargeOrderPerStep input, JobContext ctx, CancellationToken ct)
    {
        List<ShopDb> made = [];
        try
        {
            await ChargeSteps.RunAsync(
                input.Number,
                ctx,
                () =>
                {
                    var db = factory.CreateDbContext();
                    made.Add(db);
                    return db;
                },
                ct
            );
        }
        finally
        {
            foreach (var db in made)
            {
                await db.DisposeAsync();
            }
        }
    }
}
