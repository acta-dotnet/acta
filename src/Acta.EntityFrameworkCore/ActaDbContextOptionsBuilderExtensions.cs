using Microsoft.EntityFrameworkCore;

namespace Acta.EntityFrameworkCore;

/// <summary>
/// Lets an EF Core context stage Acta jobs: <c>services.AddDbContext&lt;ShopDb&gt;(o =&gt; o.UseNpgsql(cs).UseActa())</c> enqueues
/// them in the ledger, and <c>.UseActaOutbox()</c> stages them as outbox rows for a relay to carry. A context takes one
/// of the two.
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
    /// ledger. It needs no Acta container and no ledger connection, and wakes no worker. A staged call goes to the
    /// namespace its manifest declares; JSON inputs are written with Acta's default options. <paramref name="configure"/>
    /// names the outbox table when it is not the canonical one. The table and the provider package (<c>Acta.Postgres</c>,
    /// <c>Acta.SqlServer</c>, or <c>Acta.Sqlite</c>) must be present. Order it among the interceptors as <c>UseActa</c>.
    /// </summary>
    public static TBuilder UseActaOutbox<TBuilder>(this TBuilder options, Action<IActaOutboxBuilder>? configure = null)
        where TBuilder : DbContextOptionsBuilder
    {
        ArgumentNullException.ThrowIfNull(options);
        var outbox = new ActaOutboxBuilder();
        configure?.Invoke(outbox);
        // Checked after the callback, which may have registered Acta on these options itself.
        if (ActaSaveInterceptor.Find(options.Options) is { } registered)
        {
            throw registered.Outbox is null
                ? Both(options)
                : new InvalidOperationException(
                    $"{options.Options.ContextType.Name} is configured with UseActaOutbox already: call it once."
                );
        }
        options.AddInterceptors(new ActaSaveInterceptor(outbox.Build()));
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
    private JobRouteRegistry? _bound;

    public string? Schema { get; set; }

    public string? Table { get; set; }

    /// <summary>
    /// Stages <typeparamref name="TManifest"/>'s calls and inputs for <paramref name="jobNamespace"/>, as a test container's
    /// <c>BindNamespace</c> enqueues them there; an outbox that binds any manifest routes only among the ones it binds.
    /// </summary>
    internal void BindNamespace<TManifest>(string jobNamespace)
        where TManifest : class, IJobManifest =>
        _bound = (_bound ?? JobRouteRegistry.Empty).With(
            NameSyntax.Canonicalize(jobNamespace, nameof(jobNamespace), reserveSystem: true),
            TManifest.Descriptors
        );

    public ActaOutbox Build()
    {
        var table = Table ?? "acta_outbox";
        OutboxIdentifier.Validate(table, "table");
        if (Schema is not null)
        {
            OutboxIdentifier.Validate(Schema, "schema");
        }
        return new ActaOutbox(table, Schema, _bound);
    }
}
