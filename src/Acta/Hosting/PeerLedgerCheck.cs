namespace Acta;

/// <summary>
/// What a peer's session checks before its first call: that this build reads the database's schema, the preflight a host
/// runs on its own database at start, and that its ledger answers to the name the host registered it under. A session
/// that fails the check makes it again on its next connection, so a peer deployed, named or migrated meanwhile passes
/// without a restart.
/// </summary>
internal sealed class PeerLedgerCheck(string name, SchemaBootstrap bootstrap, Func<LedgerOperations> ledger)
{
    /// <summary>The name the host registered the peer under.</summary>
    public string Name => name;

    public async Task RunAsync(CancellationToken ct)
    {
        await bootstrap.PreflightAsync(ct);
        await ledger().CheckPeerAsync(name, ct);
    }
}
