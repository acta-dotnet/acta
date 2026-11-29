using Microsoft.EntityFrameworkCore;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// Lets an EF Core context stage Acta jobs: <c>services.AddDbContext&lt;ShopDb&gt;(o =&gt; o.UseNpgsql(cs).UseActa())</c> enqueues
/// them in the ledger, and <c>.UseActaOutbox(outbox =&gt; outbox.Reference&lt;BillingJobs&gt;("billing"))</c> stages them as
/// outbox rows for a relay to carry. A context takes one of the two.
/// </summary>
public static class ActaDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Lets the context stage jobs with <c>db.Enqueue(...)</c>, which its <c>SaveChangesAsync</c> then writes in the save's
    /// transaction. Register the context with <c>AddDbContext</c>, <c>AddDbContextPool</c>, or <c>AddDbContextFactory</c> in
    /// the container that holds <c>UseActa</c>: the save enqueues through that container's <see cref="IJobs"/>. Add it after
    /// an interceptor that may suppress a save, and before one that may throw after a commit or begin a transaction.
    /// </summary>
    public static TBuilder UseActa<TBuilder>(this TBuilder options)
        where TBuilder : DbContextOptionsBuilder
    {
        ArgumentNullException.ThrowIfNull(options);
        var registered = ActaSaveInterceptor.Find(options.Options);
        if (registered is { Outbox: not null })
        {
            throw Both(options);
        }
        if (registered is null)
        {
            options.AddInterceptors(ActaSaveInterceptor.Instance);
        }
        return options;
    }

    /// <summary>
    /// Lets the context stage jobs with <c>db.Enqueue(...)</c>, which its <c>SaveChangesAsync</c> then writes as rows of the
    /// external outbox, last in the save's transaction, for a relay (<c>worker.AddOutboxRelay</c>) to carry into the
    /// ledger. It needs no Acta container and no ledger connection, and wakes no worker. <paramref name="configure"/>
    /// references the manifests whose jobs the context stages; their JSON inputs are written with Acta's default options.
    /// The outbox table and the provider package (<c>Acta.Postgres</c>, <c>Acta.SqlServer</c>, or <c>Acta.Sqlite</c>) must
    /// be present. Order it among the context's interceptors as <c>UseActa</c>.
    /// </summary>
    public static TBuilder UseActaOutbox<TBuilder>(this TBuilder options, Action<IActaOutboxBuilder> configure)
        where TBuilder : DbContextOptionsBuilder
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(configure);
        var outbox = new ActaOutboxBuilder();
        configure(outbox);
        // Checked after the callback, which may have registered Acta on these options itself.
        if (ActaSaveInterceptor.Find(options.Options) is { } registered)
        {
            throw registered.Outbox is null
                ? Both(options)
                : new InvalidOperationException(
                    $"{options.Options.ContextType.Name} is configured with UseActaOutbox already: call it once, with every Reference."
                );
        }
        options.AddInterceptors(new ActaSaveInterceptor(outbox.Build(options.Options.ContextType.Name)));
        return options;
    }

    private static InvalidOperationException Both(DbContextOptionsBuilder options) =>
        new(
            $"{options.Options.ContextType.Name} is configured with both UseActa and UseActaOutbox. A context enqueues into the "
                + "ledger with UseActa or stages outbox rows with UseActaOutbox: keep one."
        );
}

/// <summary>The <see cref="IActaOutboxBuilder"/> a <c>UseActaOutbox</c> call configures.</summary>
internal sealed class ActaOutboxBuilder : IActaOutboxBuilder
{
    private readonly List<CatalogDeclaration> _references = [];

    public string? Schema { get; set; }

    public string? Table { get; set; }

    public IActaOutboxBuilder Reference<TManifest>(string jobNamespace)
        where TManifest : class, IJobManifest
    {
        CatalogDeclaration.Reference<TManifest>(_references, jobNamespace);
        return this;
    }

    public ActaOutbox Build(string contextName)
    {
        if (_references.Count == 0)
        {
            throw new InvalidOperationException(
                $"{contextName}'s UseActaOutbox references no manifest: add outbox.Reference<TManifest>(jobNamespace) for each "
                    + "manifest whose jobs it stages."
            );
        }
        var table = Table ?? "acta_outbox";
        OutboxIdentifier.Validate(table, "table");
        if (Schema is not null)
        {
            OutboxIdentifier.Validate(Schema, "schema");
        }
        return new ActaOutbox(_references, table, Schema);
    }
}
