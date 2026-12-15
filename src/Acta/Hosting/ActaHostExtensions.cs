using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// Programmatic schema migration and catalog deployment entry points for <see cref="IHost"/> and
/// <see cref="IServiceProvider"/> hosts that do not enable <see cref="IActaBuilder.AddCli"/>.
/// </summary>
public static class ActaHostExtensions
{
    /// <summary>
    /// Applies pending Acta schema migrations and deploys declared worker catalogs, returning the applied migrations and
    /// per-namespace outcomes, and throwing <see cref="ContractDriftException"/> if contract drift under
    /// <see cref="ContractDriftMode.Fail"/> refuses the deploy without <paramref name="force"/>.
    /// </summary>
    public static Task<ActaDeployment> MigrateActaAsync(this IHost host, bool force = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.MigrateActaAsync(force, ct);
    }

    /// <summary>
    /// Checks migration-history preflight and deploys declared worker catalogs, returning the per-namespace outcomes and
    /// throwing <see cref="ContractDriftException"/> if contract drift under <see cref="ContractDriftMode.Fail"/> refuses
    /// the deploy without <paramref name="force"/>.
    /// </summary>
    public static Task<ActaDeployment> DeployActaAsync(
        this IHost host,
        bool force = false,
        bool dryRun = false,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Services.DeployActaAsync(force, dryRun, ct);
    }

    /// <summary>
    /// Applies pending Acta schema migrations and deploys declared worker catalogs from a built service provider, returning
    /// the applied migrations and per-namespace outcomes, and throwing <see cref="ContractDriftException"/> if contract
    /// drift refuses the deploy without <paramref name="force"/>.
    /// </summary>
    public static async Task<ActaDeployment> MigrateActaAsync(
        this IServiceProvider services,
        bool force = false,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ValidateProviderHost(services);
        var (_, applied) = await services.GetRequiredService<SchemaBootstrap>().MigrateAsync(ct);
        var (ledger, deployed) = await services.GetRequiredService<CatalogDeployer>().DeployAsync(force, dryRun: false, ct);
        CatalogDeployer.ThrowIfRefused(deployed);
        return ActaDeployment.From(ledger, dryRun: false, applied, deployed);
    }

    /// <summary>
    /// Checks migration-history preflight and deploys declared worker catalogs from a built service provider, returning the
    /// per-namespace outcomes and throwing <see cref="ContractDriftException"/> if contract drift refuses the deploy
    /// without <paramref name="force"/>.
    /// </summary>
    public static async Task<ActaDeployment> DeployActaAsync(
        this IServiceProvider services,
        bool force = false,
        bool dryRun = false,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ValidateProviderHost(services);
        await services.GetRequiredService<SchemaBootstrap>().PreflightAsync(ct);
        var (ledger, deployed) = await services.GetRequiredService<CatalogDeployer>().DeployAsync(force, dryRun, ct);
        CatalogDeployer.ThrowIfRefused(deployed);
        return ActaDeployment.From(ledger, dryRun, [], deployed);
    }

    private static void ValidateProviderHost(IServiceProvider services)
    {
        services.GetService<IStartupValidator>()?.Validate();
        if (services.GetService<SelectedProvider>() is null)
        {
            throw new LedgerRequiredException(NoLedgerSession.Message);
        }
    }
}
