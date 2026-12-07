using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// The ledgers a host reaches beside its own (<see cref="IActaBuilder.AddLedger"/>). Each is a container of its own,
/// built on first use from the registrations the host's ledger uses and disposed with the host. A peer's provider,
/// session, ledger registry and wake transport are its own; the payload serializers, routing, options and logging are
/// the host's. It runs no worker and no hosted service.
/// </summary>
internal sealed class PeerLedgers(IServiceProvider host, IReadOnlyDictionary<string, LedgerBuilder> ledgers) : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<ServiceProvider>> _built = new(StringComparer.Ordinal);

    /// <summary>Every <c>AddLedger</c> line of the host, by name.</summary>
    public IReadOnlyDictionary<string, LedgerBuilder> Lines => ledgers;

    /// <summary>Whether the host is a hub, which has no ledger of its own to list or to read.</summary>
    public bool Hub => host.GetService<SelectedProvider>() is null;

    /// <summary>The ledger operations of the host itself, which a peer's container reaches through here.</summary>
    public LedgerOperations Home => host.GetRequiredService<LedgerOperations>();

    /// <summary>The operations of the peer registered as <paramref name="ledgerName"/>; any other name throws.</summary>
    public JobsOperations Jobs(string ledgerName)
    {
        ArgumentNullException.ThrowIfNull(ledgerName);
        var name = ledgerName.Trim().ToLowerInvariant();
        if (!ledgers.TryGetValue(name, out var peer))
        {
            var registered = ledgers.Count == 0 ? "none" : string.Join(", ", ledgers.Keys.Order(StringComparer.Ordinal));
            throw new ArgumentException(
                $"No ledger '{ledgerName}' is registered on this host. For takes a name given to AddLedger (registered: {registered}); the host's own ledger is the object For is called on.",
                nameof(ledgerName)
            );
        }

        if (peer.Provider is null)
        {
            throw new InvalidOperationException(
                $"Ledger '{name}' is registered with its API's URL only, and For calls a ledger's database. On a host that selects a "
                    + $"provider of its own, add the ledger's to the line: AddLedger(\"{name}\", l => l.UseApi(...).UsePostgres(...)), or "
                    + "UseSqlServer(...) or UseSqlite(...)."
            );
        }

        var entry = _built.GetOrAdd(
            name,
            static (_, state) =>
                new Lazy<ServiceProvider>(() => state.Self.Build(state.Peer), LazyThreadSafetyMode.ExecutionAndPublication),
            (Self: this, Peer: peer)
        );
        try
        {
            return entry.Value.GetRequiredService<JobsOperations>();
        }
        catch
        {
            // Evict a faulted entry so a transient build failure never poisons the peer for later callers; dispose any
            // provider already created if resolving JobsOperations failed after Build succeeded.
            if (_built.TryRemove(new KeyValuePair<string, Lazy<ServiceProvider>>(name, entry)) && entry.IsValueCreated)
            {
                entry.Value.Dispose();
            }
            throw;
        }
    }

    private ServiceProvider Build(LedgerBuilder peer)
    {
        var services = new ServiceCollection();

        // The host's, each by instance: a container disposes what its factories return, and these outlive the peer.
        services.AddSingleton(host.GetRequiredService<IJobPayloadSerializerRegistry>());
        services.AddSingleton(host.GetRequiredService<IOptions<JobsOptions>>());
        services.AddSingleton(host.GetRequiredService<JobRequestRouting>());
        services.AddSingleton(this);
        if (host.GetService<ILoggerFactory>() is { } logging)
        {
            services.AddSingleton(logging);
            services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        }

        // The peer's own. Its wake transport is in-process whatever the host's is, so an enqueue through a peer wakes no
        // worker: the peer's workers, in their own processes, find the job at their next poll.
        services.AddSingleton<IWorkerWakeup, InProcessWakeup>();
        services.AddSingleton<WorkerWakeupPublisher>();
        peer.Provider!(services, host.GetRequiredService<SqlProviderOptions>());
        // The check reads through the peer's own operations, which need the session that makes it: resolved when it runs.
        services.AddSingleton(sp => new PeerLedgerCheck(
            peer.Name,
            sp.GetRequiredService<SchemaBootstrap>(),
            sp.GetRequiredService<LedgerOperations>
        ));
        ActaServiceCollectionExtensions.AddOperations(services);
        ActaServiceCollectionExtensions.AddEngineOperations(services);

        // A registration the peer's graph lacks fails here, at the first use of the peer, not at some later call.
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    public void Dispose()
    {
        foreach (var built in _built.Values.Where(b => b.IsValueCreated))
        {
            built.Value.Dispose();
        }
    }
}
