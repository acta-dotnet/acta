namespace Acta.AspNetCore;

/// <summary>
/// What this host's API offers: whether the controls are enabled, the Acta version, the provider, schema and ledger
/// behind it, and the name of the header that confirms a control request. An enabled control still needs its permission.
/// </summary>
internal sealed class GetCapabilitiesResponse
{
    /// <summary>Whether this host enables the controls, which answer 403 while it does not; it does not say this caller may use them.</summary>
    public bool ControlsEnabled { get; init; }

    /// <summary>The version of Acta this host runs.</summary>
    public string EngineVersion { get; init; }

    /// <summary>The database provider this host runs on; null on a host with no database of its own.</summary>
    public string? Provider { get; init; }

    /// <summary>The database schema that holds Acta's tables; null on a host with no database of its own.</summary>
    public string? Schema { get; init; }

    /// <summary>
    /// The name of the confirmation header, which a control sends with the value true unless it sends a JSON content type or a
    /// bearer token.
    /// </summary>
    public string ConfirmationHeader { get; init; }

    /// <summary>
    /// The permissions this caller holds, of acta.read, acta.enqueue, acta.control, and acta.admin: under RequirePermissions
    /// the ones whose policy the caller satisfies, otherwise all four. A control also needs controlsEnabled.
    /// </summary>
    public IReadOnlyList<string> Permissions { get; init; }

    /// <summary>
    /// The ledger this host holds, the one it loaded or its own deploy committed, read from no database; null while it holds
    /// none.
    /// </summary>
    public GetLedgerResponse? Ledger { get; init; }

    public GetCapabilitiesResponse(
        bool ControlsEnabled,
        string EngineVersion,
        string? Provider,
        string? Schema,
        string ConfirmationHeader,
        IReadOnlyList<string> Permissions,
        GetLedgerResponse? Ledger
    )
    {
        this.ControlsEnabled = ControlsEnabled;
        this.EngineVersion = EngineVersion;
        this.Provider = Provider;
        this.Schema = Schema;
        this.ConfirmationHeader = ConfirmationHeader;
        this.Permissions = Permissions;
        this.Ledger = Ledger;
    }
}
