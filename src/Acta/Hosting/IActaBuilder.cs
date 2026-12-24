using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Acta;

/// <summary>
/// Configuration surface returned by <c>services.AddActa(...)</c>. Provider packages extend it through
/// <c>this IActaBuilder</c> extension methods (<c>j.UseSqlServer(...)</c>, <c>j.UsePostgres(...)</c>, or the embedded
/// <c>j.UseSqlite(...)</c> for the durable provider). Workers (<c>AddWorker</c>), payload serializers
/// (<see cref="AddPayloadSerializer{TSerializer}"/>), and options (<see cref="ConfigureOptions"/>) are interface
/// members rather than extensions, so the fluent chain has a stable, single-assembly contract.
/// </summary>
public interface IActaBuilder
{
    /// <summary>
    /// The underlying service collection; provider packages register their concrete
    /// implementations against it.
    /// </summary>
    IServiceCollection Services { get; }

    /// <summary>
    /// Configure the cluster-wide <see cref="JobsOptions"/>. Multiple calls compose (Options
    /// pattern delta-merges).
    /// </summary>
    IActaBuilder ConfigureOptions(Action<JobsOptions> configure);

    /// <summary>
    /// Declare a worker for the namespace <typeparamref name="TManifest"/> declares (its <see cref="JobNamespaceAttribute"/>),
    /// or the one <see cref="OverrideNamespace{TManifest}"/> names; <paramref name="configure"/> sets its alert channels,
    /// outbox relay, owner team and description. A deploy (<c>jobs deploy</c> or a development start) writes the
    /// <c>namespaces</c> row and the manifest's <c>definitions</c> and schedules; the worker's start writes its
    /// <c>workers</c> row and refuses a namespace nothing deployed. A process hosts one worker per namespace, and
    /// <c>AddActa</c> throws on a second for one. Enqueueing registers nothing.
    /// </summary>
    IActaBuilder AddWorker<TManifest>(Action<IWorkerBuilder>? configure = null)
        where TManifest : class, IJobManifest;

    /// <summary>
    /// Run <typeparamref name="TManifest"/>'s jobs under <paramref name="jobNamespace"/> in this container instead of the
    /// namespace it declares: its worker runs there, and its generated calls and inputs enqueue there. Every container
    /// that enqueues to those jobs states the same override, and a call's <see cref="JobEnqueueOptions.JobNamespace"/>
    /// still wins. The name is trimmed, lowercased and checked as every namespace is. One per manifest per container: the
    /// same name again changes nothing, and another throws <see cref="InvalidOperationException"/>.
    /// </summary>
    IActaBuilder OverrideNamespace<TManifest>(string jobNamespace)
        where TManifest : class, IJobManifest;

    /// <summary>
    /// Register an additional <see cref="IJobPayloadSerializer"/>, as a singleton the container builds: its constructor
    /// takes registered services, and its methods are called from several threads at once. The serializer's
    /// <see cref="JobPayloadFormat.Id"/> joins it to descriptor metadata; runtime payload columns resolve their
    /// serializer at dispatch via <see cref="IJobPayloadSerializerRegistry"/>.
    /// </summary>
    IActaBuilder AddPayloadSerializer<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSerializer>()
        where TSerializer : class, IJobPayloadSerializer;

    /// <summary>
    /// Wire an app-supplied source-generated JSON resolver (a <c>JsonSerializerContext</c>) for job
    /// payloads, so payload (de)serialization needs no reflection under Native AOT. It overrides the
    /// built-in reflection-based JSON serializer for the <c>json</c> format. Under reflection-off the
    /// resolver must cover every job input and result (and durable variable/signal/step) type; the
    /// recommended AOT path is typed enqueue, which routes through this serializer.
    /// </summary>
    IActaBuilder UseJsonPayloads(IJsonTypeInfoResolver resolver);

    /// <summary>
    /// Register an <see cref="IJobPipelineBehavior"/> that wraps every handler invocation: behaviors run in
    /// registration order, first outermost, and registering a type twice is a no-op. Each resolves from the
    /// per-attempt DI scope, so it may take constructor-injected dependencies including the scoped
    /// <see cref="JobContext"/>; it runs inside the attempt, after start and before complete, and must not own durable
    /// state. The default <see cref="ServiceLifetime.Scoped"/> is one instance per attempt, which a behavior needing
    /// <see cref="JobContext"/> requires; a stateless one may pass <see cref="ServiceLifetime.Singleton"/>.
    /// </summary>
    IActaBuilder AddPipelineBehavior<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TBehavior>(
        ServiceLifetime lifetime = ServiceLifetime.Scoped
    )
        where TBehavior : class, IJobPipelineBehavior;

    /// <summary>
    /// Declare that an uncaught <typeparamref name="TException"/>, or a type derived from it, ends a job at once: no
    /// retry, the failure budget untouched, reason <c>non-retryable-exception</c>, as <see cref="NotSupportedException"/>
    /// does. Only the thrown exception's own type is matched, never an inner one. A permanent job's firing fails and the
    /// job returns to Idle for its next one. Acta's own <c>sys.</c> jobs are not affected. Without a registration every
    /// exception outside Acta's built-in list is retried under the job's <c>MaxAttempts</c> and <c>Backoff</c>.
    /// </summary>
    IActaBuilder DoNotRetry<TException>()
        where TException : Exception;

    /// <summary>
    /// Registers a ledger that is not this host's own, under its name; its workers, deploys and migrations stay with its
    /// owner. <paramref name="configure"/> says how the host reaches it: by its database, <c>l.UsePostgres(...)</c>, which
    /// <see cref="IJobs.For"/> calls; by its HTTP API, <c>l.UseApi(url)</c>, which the host's HTTP API sends a request
    /// that names the ledger on to; or both. A host with a <c>UseApi</c> line sets its own
    /// <see cref="SqlProviderOptions.LedgerName"/>, and no line carries that name. A host with no provider is a hub: its
    /// lines are <c>UseApi</c> alone, and it runs no worker. Nothing connects at startup; the CLI serves the host's ledger.
    /// </summary>
    IActaBuilder AddLedger(string name, Action<ILedgerBuilder> configure);

    /// <summary>
    /// Enables the built-in <c>jobs</c> command-line runner: when the process is invoked with a leading <c>jobs</c>
    /// argument (for example <c>jobs migrate</c>, <c>jobs deploy</c>, or <c>jobs status</c>), the host runs that verb
    /// instead of starting workers and exits with its exit code. Off by default so hosts that never invoke CLI verbs
    /// never intercept process arguments and trim the CLI cleanly under Native AOT.
    /// </summary>
    IActaBuilder AddCli();
}
