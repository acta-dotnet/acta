namespace Acta.EntityFrameworkCore;

/// <summary>
/// Where a context configured with <c>UseActaOutbox</c> stages: the outbox table the relay's source reads, and the
/// namespace of a manifest the worker's container overrides. Nothing here connects to a database.
/// </summary>
public interface IActaOutboxBuilder
{
    /// <summary>
    /// Optional schema of the outbox table; when null the table resolves through the connection's default, and on SQLite
    /// it is <c>main</c>. Name the one the relay source's <c>Schema</c> names.
    /// </summary>
    string? Schema { get; set; }

    /// <summary>Optional outbox table; when null the canonical <c>acta_outbox</c> applies. Name the one the relay source's <c>Table</c> names.</summary>
    string? Table { get; set; }

    /// <summary>
    /// Stage <typeparamref name="TManifest"/>'s calls and inputs for <paramref name="jobNamespace"/> instead of the namespace
    /// it declares, as the container that runs its worker overrides it with <c>IActaBuilder.OverrideNamespace</c>. A
    /// staged job's <c>JobEnqueueOptions.JobNamespace</c> still wins. One per manifest: the same name again changes
    /// nothing, and another throws <see cref="InvalidOperationException"/>.
    /// </summary>
    void OverrideNamespace<TManifest>(string jobNamespace)
        where TManifest : class, IJobManifest;
}
