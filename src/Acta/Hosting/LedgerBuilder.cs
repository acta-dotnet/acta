using Microsoft.Extensions.DependencyInjection;

namespace Acta;

/// <summary>Default <see cref="ILedgerBuilder"/>: the peer's name and the provider registration its <c>Use{Provider}</c> left.</summary>
internal sealed class LedgerBuilder(string name) : ILedgerBuilder
{
    public string Name => name;

    /// <summary>
    /// Registers the peer's provider in the peer's own container, given the host's provider options, whose command
    /// timeout and deadlock retries the peer follows. Null until a <c>Use{Provider}</c> sets it.
    /// </summary>
    public Action<IServiceCollection, SqlProviderOptions>? Provider { get; set; }
}
