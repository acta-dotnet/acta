using System.Text.Json.Serialization;
using Acta.EntityFrameworkCore;
using Acta.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.EntityFrameworkCore;

/// <summary>
/// Multi-job <c>SaveChangesAsync</c> batching under <c>UseActa</c> and DI <see cref="IJobPayloadSerializerRegistry"/>
/// wiring in <c>UseActaOutbox</c> (unblocking Native AOT JSON resolvers and custom serializers).
/// </summary>
public sealed partial class BatchAndSerializerTests
{
    [JsonSerializable(typeof(SendInvoice))]
    private sealed partial class OutboxJsonContext : JsonSerializerContext;

    [Fact]
    public async Task SaveChangesAsync_batches_multiple_staged_jobs_and_populates_each_receipt()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-ef-batch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "shop.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = filePath }.ConnectionString;
        try
        {
            await using (var provider = BuildProvider(filePath, connectionString))
            {
                await using var bootstrapScope = provider.CreateAsyncScope();
                var db = bootstrapScope.ServiceProvider.GetRequiredService<ShopDb>();
                await db.Database.EnsureCreatedAsync(ct);

                foreach (var bootstrap in provider.GetServices<IProviderBootstrap>())
                {
                    await bootstrap.RunAsync(ct);
                }
                await provider.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct);

                var order1 = new Order { Number = "ord-1" };
                var order2 = new Order { Number = "ord-2" };
                var order3 = new Order { Number = "ord-3" };
                db.Orders.AddRange(order1, order2, order3);

                var staged1 = db.Enqueue(order1, o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)));
                var staged2 = db.Enqueue(order2, o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)));
                var staged3 = db.Enqueue(order3, o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)));

                await db.SaveChangesAsync(ct);

                Assert.NotNull(staged1.Receipt);
                Assert.NotNull(staged2.Receipt);
                Assert.NotNull(staged3.Receipt);
                Assert.Equal(staged1.Receipt!.JobRef, staged1.Ref);
                Assert.Equal(staged2.Receipt!.JobRef, staged2.Ref);
                Assert.Equal(staged3.Receipt!.JobRef, staged3.Ref);

                var jobs = provider.GetRequiredService<IJobs>();
                var input1 = await jobs.GetInputAsync<SendInvoice>(staged1.Receipt, ct);
                var input2 = await jobs.GetInputAsync<SendInvoice>(staged2.Receipt, ct);
                var input3 = await jobs.GetInputAsync<SendInvoice>(staged3.Receipt, ct);
                Assert.Equal(order1.Id, input1.OrderId);
                Assert.Equal(order2.Id, input2.OrderId);
                Assert.Equal(order3.Id, input3.OrderId);
                Assert.True(input1.OrderId > 0 && input2.OrderId > 0 && input3.OrderId > 0);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SaveChangesAsync_splits_waves_and_deduplicates_duplicate_idempotency_keys_in_same_save()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-ef-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "shop.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = filePath }.ConnectionString;
        try
        {
            await using (var provider = BuildProvider(filePath, connectionString))
            {
                await using var bootstrapScope = provider.CreateAsyncScope();
                var db = bootstrapScope.ServiceProvider.GetRequiredService<ShopDb>();
                await db.Database.EnsureCreatedAsync(ct);

                foreach (var bootstrap in provider.GetServices<IProviderBootstrap>())
                {
                    await bootstrap.RunAsync(ct);
                }
                await provider.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct);

                var order1 = new Order { Number = "dup-1" };
                var order2 = new Order { Number = "dup-2" };
                var order3 = new Order { Number = "distinct-3" };
                db.Orders.AddRange(order1, order2, order3);

                var first = db.Enqueue(
                    order1,
                    o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)),
                    o => o.IdempotencyKey("inv-dup")
                );
                var duplicate = db.Enqueue(
                    order2,
                    o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)),
                    o => o.IdempotencyKey(" inv-dup ")
                );
                var distinct = db.Enqueue(
                    order3,
                    o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)),
                    o => o.IdempotencyKey("inv-other")
                );

                await db.SaveChangesAsync(ct);

                Assert.NotNull(first.Receipt);
                Assert.NotNull(duplicate.Receipt);
                Assert.NotNull(distinct.Receipt);
                Assert.Equal(EnqueueJobAction.Inserted, first.Receipt!.Action);
                Assert.Equal(EnqueueJobAction.Deduplicated, duplicate.Receipt!.Action);
                Assert.Equal(first.Receipt.JobId, duplicate.Receipt.JobId);
                Assert.Equal(first.Receipt.JobRef, duplicate.Receipt.JobRef);
                Assert.Equal(first.Receipt.JobRef, duplicate.Ref);
                Assert.Equal(EnqueueJobAction.Inserted, distinct.Receipt!.Action);
                Assert.NotEqual(first.Receipt.JobId, distinct.Receipt.JobId);

                var jobs = provider.GetRequiredService<IJobs>();
                var kept = await jobs.GetInputAsync<SendInvoice>(first.Receipt, ct);
                var other = await jobs.GetInputAsync<SendInvoice>(distinct.Receipt, ct);
                Assert.Equal("dup-1", kept.Number);
                Assert.Equal("distinct-3", other.Number);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private static ServiceProvider BuildProvider(string filePath, string connectionString)
    {
        var services = new ServiceCollection();
        services.UseActa(j =>
        {
            j.UseSqliteFile(filePath);
            j.AddWorker<EntityFrameworkCoreJobs>();
            j.ConfigureOptions(o => o.Advanced.RunSystemJobs = false);
            j.DisableCli();
        });
        services.AddDbContext<ShopDb>(o => o.UseSqlite(connectionString).UseActa());
        return services.BuildServiceProvider(validateScopes: true);
    }

    [Fact]
    public async Task UseActaOutbox_resolves_DI_serializer_registry_for_AOT_json_and_custom_formats()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Path.Combine(Path.GetTempPath(), "acta-ef-outbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var filePath = Path.Combine(dir, "outbox.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = filePath }.ConnectionString;
        try
        {
            var tracking = new TrackingJsonSerializer(JsonJobPayloadSerializer.WithResolver(OutboxJsonContext.Default));
            var registry = new JobPayloadSerializerRegistry([tracking, BytesJobPayloadSerializer.Default, new PackedSerializer()]);

            var services = new ServiceCollection();
            services.AddSingleton<IJobPayloadSerializerRegistry>(registry);
            services.AddDbContext<ShopDb>(o => o.UseSqlite(connectionString).UseActaOutbox());

            await using (var provider = services.BuildServiceProvider(validateScopes: true))
            {
                await using var scope = provider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
                await db.Database.EnsureCreatedAsync(ct);
                await SqliteMigrations.ApplyOutboxAsync(connectionString, ct: ct);

                var order = new Order { Number = "aot-1" };
                db.Orders.Add(order);
                var jsonJob = db.Enqueue(order, o => EntityFrameworkCoreJobs.SendInvoice(new SendInvoice(o.Id, o.Number)));
                var packedJob = db.Enqueue(EntityFrameworkCoreJobs.SendPackedInvoice(new PackedInvoice("aot-1")));

                await db.SaveChangesAsync(ct);

                Assert.Equal(1, tracking.SerializeCalls);
                Assert.NotNull(jsonJob.Ref);
                Assert.NotNull(packedJob.Ref);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private sealed class TrackingJsonSerializer(IJobPayloadSerializer inner) : IJobPayloadSerializer
    {
        public int SerializeCalls { get; private set; }

        public JobPayloadFormat Format => inner.Format;

        public JobPayload Serialize<T>(T value)
        {
            SerializeCalls++;
            return inner.Serialize(value);
        }

        public T Deserialize<T>(JobPayload payload) => inner.Deserialize<T>(payload);
    }
}
