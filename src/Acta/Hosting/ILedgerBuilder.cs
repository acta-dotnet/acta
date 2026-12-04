namespace Acta;

/// <summary>
/// Says how a host reaches a ledger that is not its own, inside <see cref="IActaBuilder.AddLedger"/>: by its database,
/// by its HTTP API, or both. Each provider package adds its <c>Use{Provider}</c> to it, which takes the ledger's
/// connection string and schema and nothing else: a host neither names, describes nor migrates a ledger that is not its
/// own.
/// </summary>
public interface ILedgerBuilder
{
    /// <summary>The name the ledger is registered under, in its stored form, which <see cref="IJobs.For"/> takes.</summary>
    string Name { get; }

    /// <summary>
    /// Where the ledger's HTTP API is mounted: an absolute <c>http</c> or <c>https</c> URL with no user info, query or
    /// fragment, as <c>https://us.internal/acta/api</c>; a trailing slash is dropped. <see cref="ILedger.ListAsync"/>
    /// answers it. A line with a URL and no provider is not reached through <see cref="IJobs.For"/>.
    /// </summary>
    ILedgerBuilder UseApi(string url);
}
