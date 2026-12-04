namespace Acta;

/// <summary>
/// Says where a peer ledger lives, inside <see cref="IActaBuilder.AddLedger"/>. Each provider package adds its
/// <c>Use{Provider}</c> to it, which takes the peer's connection string and schema and nothing else: a host neither
/// names, describes nor migrates a ledger that is not its own.
/// </summary>
public interface ILedgerBuilder
{
    /// <summary>The name the peer is registered under, in its stored form, which <see cref="IJobs.For"/> takes.</summary>
    string Name { get; }
}
