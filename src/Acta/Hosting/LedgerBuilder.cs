using Microsoft.Extensions.DependencyInjection;

namespace Acta;

/// <summary>
/// Default <see cref="ILedgerBuilder"/>: the ledger's name, the provider registration its <c>Use{Provider}</c> left, and
/// its API's URL.
/// </summary>
internal sealed class LedgerBuilder(string name) : ILedgerBuilder
{
    public string Name => name;

    /// <summary>
    /// Registers the peer's provider in the peer's own container, given the host's provider options, whose command
    /// timeout and deadlock retries the peer follows. Null until a <c>Use{Provider}</c> sets it.
    /// </summary>
    public Action<IServiceCollection, SqlProviderOptions>? Provider { get; set; }

    /// <summary>The URL <see cref="UseApi"/> took, with no trailing slash. Null until it is called.</summary>
    public string? ApiUrl { get; private set; }

    public ILedgerBuilder UseApi(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (ApiUrl is not null)
        {
            throw new InvalidOperationException($"Ledger '{Name}' already has an API URL. Call UseApi once inside its AddLedger callback.");
        }

        if (
            !Uri.TryCreate(url, UriKind.Absolute, out var api)
            || (api.Scheme != Uri.UriSchemeHttp && api.Scheme != Uri.UriSchemeHttps)
            // An "@" with nothing before it leaves no user info to read, and stays in the text.
            || url.Contains('@', StringComparison.Ordinal)
            || api.Query.Length > 0
            || api.Fragment.Length > 0
        )
        {
            throw new ArgumentException(
                $"'{url}' is not the URL of a ledger's API: an absolute http or https URL with no user info, query or fragment, "
                    + "as https://us.internal/acta/api.",
                nameof(url)
            );
        }

        ApiUrl = api.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return this;
    }
}
