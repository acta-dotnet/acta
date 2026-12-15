namespace Acta;

/// <summary>
/// What a programmatic <see cref="ActaHostExtensions.MigrateActaAsync(Microsoft.Extensions.Hosting.IHost, bool, CancellationToken)"/>
/// or <see cref="ActaHostExtensions.DeployActaAsync(Microsoft.Extensions.Hosting.IHost, bool, bool, CancellationToken)"/> run
/// did: the ledger as committed (or before a dry run), whether <see cref="DryRun"/> rolled the catalog writes back, the
/// schema migrations applied in order (empty on a deploy or an up-to-date schema), and each worker namespace's deployment.
/// </summary>
public sealed record ActaDeployment(
    GetLedgerResponse? Ledger,
    bool DryRun,
    IReadOnlyList<string> AppliedMigrations,
    IReadOnlyList<ActaNamespaceDeployment> Namespaces
)
{
    internal static ActaDeployment From(
        GetLedgerResponse? ledger,
        bool dryRun,
        IReadOnlyList<string> appliedMigrations,
        IReadOnlyList<NamespaceDeployment> namespaces
    ) => new(ledger, dryRun, appliedMigrations, [.. namespaces.Select(ActaNamespaceDeployment.From)]);
}
