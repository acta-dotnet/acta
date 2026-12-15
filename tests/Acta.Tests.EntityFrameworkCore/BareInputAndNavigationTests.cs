using System.Text.Json;
using System.Text.Json.Serialization;
using Acta.EntityFrameworkCore;
using Acta.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

public sealed record SendReceipt(int OrderId, string Number, string CustomerEmail, string? BillingEmail, int LineCount, int TagCount);

public sealed record QuoteReceipt(int OrderId);

public static class ReceiptJobs
{
    [Job("send-receipt")]
    public static void Send(SendReceipt input) => _ = input;

    [Job("quote-receipt")]
    public static string Quote(QuoteReceipt input) => $"quote-{input.OrderId}";
}

/// <summary>
/// Bare-input <c>db.Enqueue(...)</c> overloads, overload resolution alongside generated <c>JobCall</c> overloads, and
/// preservation of loaded reference, field-backed, and collection navigation properties in <c>Saved</c>.
/// </summary>
public sealed partial class BareInputAndNavigationTests
{
    [JsonSerializable(typeof(SendReceipt))]
    private sealed partial class ReceiptJsonContext : JsonSerializerContext;

    [Fact]
    public async Task UseActa_preserves_loaded_reference_field_and_collection_navigations_alongside_generated_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dir, filePath, connectionString) = CreateTempDatabase("acta-ef-nav-direct-");
        try
        {
            await using var provider = BuildDirectProvider(filePath, connectionString);
            await BootstrapDirectAsync(provider, ct);

            await using (var seedScope = provider.CreateAsyncScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<RichOrderDb>();
                db.Customers.AddRange(new Customer { Email = "primary@example.com" }, new Customer { Email = "billing@example.com" });
                await db.SaveChangesAsync(ct);
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();
                var primary = await db.Customers.SingleAsync(c => c.Email == "primary@example.com", ct);
                var billing = await db.Customers.SingleAsync(c => c.Email == "billing@example.com", ct);

                var order = new RichOrder
                {
                    Number = "ord-nav-1",
                    Customer = primary,
                    Lines = [new OrderLine { Sku = "SKU-1" }, new OrderLine { Sku = "SKU-2" }],
                };
                order.SetBillingCustomer(billing);
                order.Tags.Add(new ShippingTag { Label = "fragile" });
                order.Tags.Add(new ShippingTag { Label = "express" });
                order.Tags.Add(new ShippingTag { Label = "insured" });
                db.RichOrders.Add(order);

                var fromCall = db.Enqueue(order, o =>
                    EntityFrameworkCoreJobs.SendReceipt(
                        new SendReceipt(o.Id, o.Number, o.Customer.Email, o.BillingCustomer?.Email, o.Lines.Count, o.Tags.Count)
                    )
                );
                var fromBare = db.Enqueue(order, o => new SendReceipt(
                    o.Id,
                    o.Number + "-bare",
                    o.Customer.Email,
                    o.BillingCustomer?.Email,
                    o.Lines.Count,
                    o.Tags.Count
                ));
                var directBare = db.Enqueue(new SendReceipt(77, "direct-bare", "direct@example.com", null, 0, 0));

                await db.SaveChangesAsync(ct);

                Assert.True(order.Id > 0);
                Assert.NotNull(fromCall.Receipt);
                Assert.NotNull(fromBare.Receipt);
                Assert.NotNull(directBare.Receipt);

                var jobs = provider.GetRequiredService<IJobs>();
                var callInput = await jobs.GetInputAsync<SendReceipt>(fromCall.Receipt, ct);
                var bareInput = await jobs.GetInputAsync<SendReceipt>(fromBare.Receipt, ct);
                var directInput = await jobs.GetInputAsync<SendReceipt>(directBare.Receipt, ct);

                Assert.Equal(new SendReceipt(order.Id, "ord-nav-1", "primary@example.com", "billing@example.com", 2, 3), callInput);
                Assert.Equal(new SendReceipt(order.Id, "ord-nav-1-bare", "primary@example.com", "billing@example.com", 2, 3), bareInput);
                Assert.Equal(new SendReceipt(77, "direct-bare", "direct@example.com", null, 0, 0), directInput);
            }
        }
        finally
        {
            CleanupTempDatabase(dir);
        }
    }

    [Fact]
    public async Task UseActa_preserves_navigations_queried_with_Include_on_update()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dir, filePath, connectionString) = CreateTempDatabase("acta-ef-nav-include-");
        try
        {
            await using var provider = BuildDirectProvider(filePath, connectionString);
            await BootstrapDirectAsync(provider, ct);

            int orderId;
            await using (var seedScope = provider.CreateAsyncScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<RichOrderDb>();
                var customer = new Customer { Email = "loaded@example.com" };
                var order = new RichOrder
                {
                    Number = "initial",
                    Customer = customer,
                    Lines = [new OrderLine { Sku = "A" }, new OrderLine { Sku = "B" }],
                };
                order.Tags.Add(new ShippingTag { Label = "priority" });
                db.RichOrders.Add(order);
                await db.SaveChangesAsync(ct);
                orderId = order.Id;
            }

            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();
                var loaded = await db
                    .RichOrders.Include(o => o.Customer)
                    .Include(o => o.Lines)
                    .Include(o => o.Tags)
                    .SingleAsync(o => o.Id == orderId, ct);
                loaded.Number = "updated";

                var staged = db.Enqueue(loaded, o => new SendReceipt(
                    o.Id,
                    o.Number,
                    o.Customer.Email,
                    o.BillingCustomer?.Email,
                    o.Lines.Count,
                    o.Tags.Count
                ));

                await db.SaveChangesAsync(ct);

                var jobs = provider.GetRequiredService<IJobs>();
                var input = await jobs.GetInputAsync<SendReceipt>(staged.Receipt!, ct);
                Assert.Equal(new SendReceipt(orderId, "updated", "loaded@example.com", null, 2, 1), input);
            }
        }
        finally
        {
            CleanupTempDatabase(dir);
        }
    }

    [Fact]
    public async Task UseActaOutbox_preserves_loaded_navigations_and_supports_bare_input_with_AOT_serializer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dir, filePath, connectionString) = CreateTempDatabase("acta-ef-nav-outbox-");
        try
        {
            var registry = new JobPayloadSerializerRegistry([
                JsonJobPayloadSerializer.WithResolver(ReceiptJsonContext.Default),
                BytesJobPayloadSerializer.Default,
            ]);
            var services = new ServiceCollection();
            services.AddSingleton<IJobPayloadSerializerRegistry>(registry);
            services.AddDbContext<RichOrderDb>(o => o.UseSqlite(connectionString).UseActaOutbox());

            await using var provider = services.BuildServiceProvider(validateScopes: true);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();
            await db.Database.EnsureCreatedAsync(ct);
            await SqliteMigrations.ApplyOutboxAsync(connectionString, ct: ct);

            var primary = new Customer { Email = "outbox@example.com" };
            var billing = new Customer { Email = "outbox-bill@example.com" };
            db.Customers.AddRange(primary, billing);
            await db.SaveChangesAsync(ct);

            var order = new RichOrder
            {
                Number = "outbox-1",
                Customer = primary,
                Lines = [new OrderLine { Sku = "X" }],
            };
            order.SetBillingCustomer(billing);
            order.Tags.Add(new ShippingTag { Label = "cold" });
            order.Tags.Add(new ShippingTag { Label = "fragile" });
            db.RichOrders.Add(order);

            var fromEntity = db.Enqueue(
                order,
                o => new SendReceipt(o.Id, o.Number, o.Customer.Email, o.BillingCustomer?.Email, o.Lines.Count, o.Tags.Count),
                o => o.CorrelationKey("outbox-nav")
            );
            var direct = db.Enqueue(new SendReceipt(55, "outbox-direct", "direct@example.com", null, 0, 0), o =>
                o.CorrelationKey("outbox-nav")
            );

            await db.SaveChangesAsync(ct);

            Assert.True(order.Id > 0);
            Assert.NotNull(fromEntity.Ref);
            Assert.NotNull(direct.Ref);
            Assert.Null(fromEntity.Receipt);
            Assert.Null(direct.Receipt);

            var rows = await ReadOutboxAsync(connectionString, "outbox-nav", ct);
            Assert.Equal(2, rows.Count);
            var entityRow = Assert.Single(rows, r => r.JobRef == fromEntity.Ref!.Value.Value);
            var directRow = Assert.Single(rows, r => r.JobRef == direct.Ref!.Value.Value);
            Assert.Equal(new SendReceipt(order.Id, "outbox-1", "outbox@example.com", "outbox-bill@example.com", 1, 2), entityRow.Input);
            Assert.Equal(new SendReceipt(55, "outbox-direct", "direct@example.com", null, 0, 0), directRow.Input);
        }
        finally
        {
            CleanupTempDatabase(dir);
        }
    }

    [Fact]
    public async Task Overload_resolution_handles_all_six_enqueue_forms_without_ambiguity()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dir, filePath, connectionString) = CreateTempDatabase("acta-ef-overloads-");
        try
        {
            await using var provider = BuildDirectProvider(filePath, connectionString);
            await BootstrapDirectAsync(provider, ct);

            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();
            var customer = new Customer { Email = "ov@example.com" };
            var order = new RichOrder { Number = "ov-1", Customer = customer };
            db.Customers.Add(customer);
            db.RichOrders.Add(order);

            var call = db.Enqueue(EntityFrameworkCoreJobs.SendReceipt(new SendReceipt(1, "call", "a@b.c", null, 0, 0)));
            var resultCall = db.Enqueue(EntityFrameworkCoreJobs.QuoteReceipt(new QuoteReceipt(2)));
            var bare = db.Enqueue(new SendReceipt(3, "bare", "a@b.c", null, 0, 0));
            var entityCall = db.Enqueue(order, o =>
                EntityFrameworkCoreJobs.SendReceipt(new SendReceipt(o.Id, o.Number, o.Customer.Email, null, 0, 0))
            );
            var entityResultCall = db.Enqueue(order, o => EntityFrameworkCoreJobs.QuoteReceipt(new QuoteReceipt(o.Id)));
            var entityBare = db.Enqueue(order, o => new SendReceipt(o.Id, o.Number + "-bare", o.Customer.Email, null, 0, 0));

            await db.SaveChangesAsync(ct);

            var jobs = provider.GetRequiredService<IJobs>();
            Assert.Equal(1, (await jobs.GetInputAsync<SendReceipt>(call.Receipt!, ct)).OrderId);
            Assert.Equal(2, (await jobs.GetInputAsync<QuoteReceipt>(resultCall.Receipt!, ct)).OrderId);
            Assert.Equal(3, (await jobs.GetInputAsync<SendReceipt>(bare.Receipt!, ct)).OrderId);
            Assert.Equal(order.Id, (await jobs.GetInputAsync<SendReceipt>(entityCall.Receipt!, ct)).OrderId);
            Assert.Equal(order.Id, (await jobs.GetInputAsync<QuoteReceipt>(entityResultCall.Receipt!, ct)).OrderId);
            Assert.Equal("ov-1-bare", (await jobs.GetInputAsync<SendReceipt>(entityBare.Receipt!, ct)).Number);
        }
        finally
        {
            CleanupTempDatabase(dir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enqueue_refuses_unknown_bare_input_immediately_without_poisoning_later_saves(bool outbox)
    {
        var ct = TestContext.Current.CancellationToken;
        var (dir, filePath, connectionString) = CreateTempDatabase(outbox ? "acta-ef-unknown-outbox-" : "acta-ef-unknown-direct-");
        try
        {
            ServiceProvider provider;
            if (outbox)
            {
                var services = new ServiceCollection();
                services.AddDbContext<RichOrderDb>(o => o.UseSqlite(connectionString).UseActaOutbox());
                provider = services.BuildServiceProvider(validateScopes: true);
            }
            else
            {
                provider = BuildDirectProvider(filePath, connectionString);
                await BootstrapDirectAsync(provider, ct);
            }

            await using (provider)
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();
                if (outbox)
                {
                    await db.Database.EnsureCreatedAsync(ct);
                    await SqliteMigrations.ApplyOutboxAsync(connectionString, ct: ct);
                }

                var customer = new Customer { Email = "unknown@example.com" };
                var order = new RichOrder { Number = "unk-1", Customer = customer };
                db.Customers.Add(customer);
                db.RichOrders.Add(order);

                Assert.Throws<InvalidOperationException>(() => db.Enqueue(new UnregisteredInput("direct")));
                Assert.Throws<InvalidOperationException>(() => db.Enqueue(order, o => new UnregisteredInput(o.Number)));

                // Neither rejected call may remain staged: the save succeeds cleanly.
                await db.SaveChangesAsync(ct);
                Assert.True(order.Id > 0);
            }
        }
        finally
        {
            CleanupTempDatabase(dir);
        }
    }

    [Fact]
    public async Task Snapshot_writes_navigation_backing_field_before_setter_to_avoid_setter_side_effects()
    {
        var ct = TestContext.Current.CancellationToken;
        var (dir, filePath, connectionString) = CreateTempDatabase("acta-ef-nav-field-");
        try
        {
            await using var provider = BuildDirectProvider(filePath, connectionString);
            await BootstrapDirectAsync(provider, ct);

            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();

            var customer = new Customer { Email = "setter@example.com" };
            db.Customers.Add(customer);
            await db.SaveChangesAsync(ct);

            var order = new RichOrder { Number = "setter-1", Customer = customer };
            db.RichOrders.Add(order);
            customer.TrackSetterMutations = true;

            var staged = db.Enqueue(order, o => new SendReceipt(o.Id, o.Number, o.Customer.Email, null, 0, 0));
            await db.SaveChangesAsync(ct);

            Assert.Equal(0, customer.SetterMutations);
            var jobs = provider.GetRequiredService<IJobs>();
            var savedInput = await jobs.GetInputAsync<SendReceipt>(staged.Receipt!, ct);
            Assert.Equal("setter@example.com", savedInput.CustomerEmail);
        }
        finally
        {
            CleanupTempDatabase(dir);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enqueue_runs_configure_once_and_accepts_boxed_job_call(bool outbox)
    {
        var ct = TestContext.Current.CancellationToken;
        var (dir, filePath, connectionString) = CreateTempDatabase(outbox ? "acta-ef-box-outbox-" : "acta-ef-box-direct-");
        try
        {
            ServiceProvider provider;
            if (outbox)
            {
                var registry = new JobPayloadSerializerRegistry([
                    JsonJobPayloadSerializer.WithResolver(ReceiptJsonContext.Default),
                    BytesJobPayloadSerializer.Default,
                ]);
                var services = new ServiceCollection();
                services.AddSingleton<IJobPayloadSerializerRegistry>(registry);
                services.AddDbContext<RichOrderDb>(o => o.UseSqlite(connectionString).UseActaOutbox());
                provider = services.BuildServiceProvider(validateScopes: true);
            }
            else
            {
                provider = BuildDirectProvider(filePath, connectionString);
                await BootstrapDirectAsync(provider, ct);
            }

            await using (provider)
            await using (var scope = provider.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();
                if (outbox)
                {
                    await db.Database.EnsureCreatedAsync(ct);
                    await SqliteMigrations.ApplyOutboxAsync(connectionString, ct: ct);
                }

                var calls = 0;
                var keys = new Queue<string>(["k-once"]);
                var bare = db.Enqueue(new SendReceipt(10, "once", "once@example.com", null, 0, 0), o =>
                {
                    calls++;
                    o.IdempotencyKey(keys.Dequeue());
                });
                object boxed = EntityFrameworkCoreJobs.SendReceipt(new SendReceipt(11, "boxed", "boxed@example.com", null, 0, 0));
                var fromBoxed = db.Enqueue(boxed);

                await db.SaveChangesAsync(ct);

                Assert.Equal(1, calls);
                Assert.NotNull(bare.Ref);
                Assert.NotNull(fromBoxed.Ref);
            }
        }
        finally
        {
            CleanupTempDatabase(dir);
        }
    }

    private sealed record UnregisteredInput(string Value);

    private static (string Dir, string FilePath, string ConnectionString) CreateTempDatabase(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "rich.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = filePath }.ConnectionString;
        return (dir, filePath, connectionString);
    }

    private static void CleanupTempDatabase(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static ServiceProvider BuildDirectProvider(string filePath, string connectionString)
    {
        var services = new ServiceCollection();
        services.AddActa(j =>
        {
            j.UseSqliteFile(filePath);
            j.AddWorker<EntityFrameworkCoreJobs>();
            j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
        });
        services.AddDbContext<RichOrderDb>(o => o.UseSqlite(connectionString).UseActa());
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task BootstrapDirectAsync(ServiceProvider provider, CancellationToken ct)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RichOrderDb>();
        await db.Database.EnsureCreatedAsync(ct);

        foreach (var bootstrap in provider.GetServices<IProviderBootstrap>())
        {
            await bootstrap.RunAsync(ct);
        }
        await provider.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct);
    }

    private static async Task<List<(Guid JobRef, SendReceipt Input)>> ReadOutboxAsync(
        string connectionString,
        string correlationKey,
        CancellationToken ct
    )
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT job_ref, input FROM acta_outbox WHERE correlation_key = @key";
        command.Parameters.AddWithValue("@key", correlationKey);
        await using var reader = await command.ExecuteReaderAsync(ct);
        List<(Guid, SendReceipt)> rows = [];
        while (await reader.ReadAsync(ct))
        {
            var input = JsonSerializer.Deserialize<SendReceipt>(
                reader.GetFieldValue<byte[]>(1),
                JsonJobPayloadSerializer.DefaultJsonOptions
            );
            rows.Add((reader.GetGuid(0), input!));
        }
        return rows;
    }

    private sealed class Customer
    {
        public int Id { get; set; }

        public string Email { get; set; } = "";

        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public bool TrackSetterMutations { get; set; }

        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public int SetterMutations { get; set; }
    }

    private sealed class OrderLine
    {
        public int Id { get; set; }

        public int RichOrderId { get; set; }

        public string Sku { get; set; } = "";
    }

    private sealed class ShippingTag
    {
        public int Id { get; set; }

        public int RichOrderId { get; set; }

        public string Label { get; set; } = "";
    }

    private sealed class RichOrder
    {
        private Customer _customer = null!;
        private Customer? _billingCustomer;

        public int Id { get; set; }

        public string Number { get; set; } = "";

        public int CustomerId { get; set; }

        public Customer Customer
        {
            get => _customer;
            set
            {
                if (value is { TrackSetterMutations: true })
                {
                    value.SetterMutations++;
                }
                _customer = value!;
            }
        }

        public int? BillingCustomerId { get; set; }

        public Customer? BillingCustomer => _billingCustomer;

        public List<OrderLine> Lines { get; set; } = [];

        public ICollection<ShippingTag> Tags { get; } = new List<ShippingTag>();

        public void SetBillingCustomer(Customer customer) => _billingCustomer = customer;
    }

    private sealed class RichOrderDb(DbContextOptions<RichOrderDb> options) : DbContext(options)
    {
        public DbSet<Customer> Customers => Set<Customer>();

        public DbSet<RichOrder> RichOrders => Set<RichOrder>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Customer>(e =>
            {
                e.ToTable("customers");
                e.Property(c => c.Email).HasMaxLength(128);
            });
            modelBuilder.Entity<OrderLine>(e =>
            {
                e.ToTable("order_lines");
                e.Property(l => l.Sku).HasMaxLength(64);
            });
            modelBuilder.Entity<ShippingTag>(e =>
            {
                e.ToTable("shipping_tags");
                e.Property(t => t.Label).HasMaxLength(64);
            });
            modelBuilder.Entity<RichOrder>(e =>
            {
                e.ToTable("rich_orders");
                e.Property(o => o.Number).HasMaxLength(64);
                e.HasOne(o => o.Customer).WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Restrict);
                e.Navigation(o => o.Customer).HasField("_customer");
                e.HasOne(o => o.BillingCustomer)
                    .WithMany()
                    .HasForeignKey(o => o.BillingCustomerId)
                    .IsRequired(false)
                    .OnDelete(DeleteBehavior.Restrict);
                e.Navigation(o => o.BillingCustomer).HasField("_billingCustomer");
                e.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.RichOrderId);
                e.HasMany(o => o.Tags).WithOne().HasForeignKey(t => t.RichOrderId);
            });
        }
    }
}
