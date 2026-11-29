namespace Acta.EntityFrameworkCore;

/// <summary>
/// What a context configured with <c>UseActaOutbox</c> stages: the manifests whose jobs it may stage, each under its
/// namespace, and the outbox table the relay's source reads. Nothing here connects to a database.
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
    /// Lets the context stage <typeparamref name="TManifest"/>'s jobs as rows for <paramref name="jobNamespace"/>, the way
    /// <c>IActaBuilder.Reference</c> makes them enqueueable. The relay delivers each row to the namespace it names.
    /// </summary>
    IActaOutboxBuilder Reference<TManifest>(string jobNamespace)
        where TManifest : class, IJobManifest;
}
