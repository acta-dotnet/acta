using System.Collections.Immutable;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// Deploys the host's catalog: the database's ledger row first, then every namespace it runs a worker for gets its
/// definitions and schedules written by <see cref="CatalogRegistrar"/>, all in one transaction, so a failure or a refusal
/// in any namespace leaves every one as it was. A worker start writes none of it.
/// </summary>
internal sealed class CatalogDeployer(
    CatalogRegistrar registrar,
    DeploymentsOperations deployments,
    LedgerOperations ledger,
    LedgerRegistry registry,
    IDbSession session,
    IActaClock clock,
    IOptions<JobsOptions> options,
    IReadOnlyList<WorkerRegistration> registrations,
    ILogger log
)
{
    /// <summary>
    /// What <c>jobs deploy</c> and <c>jobs migrate</c> run: deploys each namespace and records the deploying version
    /// there, and answers the ledger as committed and what happened in each namespace, in name order. A version that
    /// deployed in a namespace before and is not its current one is an older build: it writes nothing there unless
    /// <paramref name="force"/> is set, which also deploys contract drift that <see cref="ContractDriftMode.Fail"/>
    /// refuses. A refused deploy, and a <paramref name="dryRun"/>, run whole and roll back every namespace together, so
    /// their answer is the deploy's own beside the ledger as it was before. A host with no worker deploys the ledger alone.
    /// </summary>
    public Task<(GetLedgerResponse? Ledger, IReadOnlyList<NamespaceDeployment> Namespaces)> DeployAsync(
        bool force,
        bool dryRun,
        CancellationToken ct
    ) => DeployAsync(recorded: true, force, dryRun, ct);

    /// <summary>
    /// What a start under <c>MigrateOnStartup</c> runs, before any worker starts: deploys each namespace no verb has
    /// deployed and records nothing, so the namespace stays open to any build. A namespace with a recorded version is
    /// left as it is. Contract drift under <see cref="ContractDriftMode.Fail"/> throws, with nothing written.
    /// </summary>
    public async Task DeployUnrecordedAsync(CancellationToken ct)
    {
        var refused = (await DeployAsync(recorded: false, force: false, dryRun: false, ct)).Namespaces.Where(d => d.Refused).ToList();
        if (refused.Count > 0)
        {
            var jobs = refused.Select(d =>
                $"namespace '{d.NamespaceName}' for: "
                + string.Join(
                    ", ",
                    d.PayloadDrifts.Select(p => p.JobName).Union(d.NameDrifts.Where(n => n.RemovalProven).Select(n => n.JobName))
                )
            );
            throw new ContractDriftException(
                $"Contract drift in {string.Join("; ", jobs)}: a payload contract changed or a durable name was removed. "
                    + "The deploy is refused because ContractDriftMode is Fail; nothing was written."
            );
        }
    }

    private async Task<(GetLedgerResponse? Ledger, IReadOnlyList<NamespaceDeployment> Namespaces)> DeployAsync(
        bool recorded,
        bool force,
        bool dryRun,
        CancellationToken ct
    )
    {
        var version = WorkerRuntimeInitializer.DeploymentVersionOf(options.Value);

        // Every namespace's descriptors pass their shape checks before the transaction opens.
        var planned = registrations
            .OrderBy(r => r.NamespaceName, StringComparer.Ordinal)
            .Select(r => (Registration: r, Descriptors: CatalogRegistrar.CollectDescriptors(r, options.Value)))
            .ToList();

        // Minted once, so a retried attempt offers the same ref.
        var ledgerRef = LedgerRef.New();
        var (registered, deployed) = await session.RunInTransactionAsync(
            (transaction, token) => DeployOnceAsync(transaction, ledgerRef, planned, version, recorded, force, token),
            attempt => Commits(attempt.Namespaces),
            ct
        );

        // A dry run and a refusal rolled the ledger row back with the rest, so the ledger stands as the deploy found it.
        if (!Commits(deployed))
        {
            return (registered.Existing, deployed);
        }

        // Once, after the commit, and never for a retried attempt: the host keeps the ledger, and each namespace warns.
        registry.Store(registered.Ledger);
        if (registered.Existing?.LedgerName is null && registered.Ledger.LedgerName is { } name)
        {
            ActaLog.LedgerNamed(log, registered.Ledger.LedgerRef.ToString(), name);
        }

        foreach (var d in deployed)
        {
            ContractDriftPolicy.Warn(log, d.NamespaceName, d.PayloadDrifts, d.NameDrifts);
            foreach (var job in d.Paused)
            {
                ActaLog.RecurringJobPaused(log, d.NamespaceName, job);
            }
        }

        return (registered.Ledger, deployed);

        bool Commits(IReadOnlyList<NamespaceDeployment> results) => !dryRun && !results.Any(d => d.Refused);
    }

    /// <summary>
    /// One attempt. The ledger comes first and its name is checked before anything else is written; the next statement
    /// takes every namespace's schedule lock, so two deploys that share a namespace run one after the other.
    /// </summary>
    private async Task<(RegisterLedgerResponse Ledger, IReadOnlyList<NamespaceDeployment> Namespaces)> DeployOnceAsync(
        DbTransaction transaction,
        LedgerRef ledgerRef,
        List<(WorkerRegistration Registration, ImmutableArray<JobDescriptor> Descriptors)> planned,
        string version,
        bool recorded,
        bool force,
        CancellationToken ct
    )
    {
        var registered = await ledger.RegisterLedgerAsync(
            new(transaction, ledgerRef, registry.ConfiguredName, registry.ConfiguredDisplayName, registry.ConfiguredDescription),
            ct
        );
        registry.Check(registered.Ledger);
        if (planned.Count == 0)
        {
            return (registered, []);
        }

        var environment = options.Value.EnvironmentName;
        var started = (
            await deployments.StartDeploymentAsync(transaction, [.. planned.Select(p => p.Registration.NamespaceName)], version, ct)
        ).Namespaces.ToDictionary(n => n.NamespaceName, StringComparer.Ordinal);

        // The plan's clock is read once the schedule locks are held, so every admission that could move a cursor has
        // committed before it, and a retime seeds no cursor on an occurrence one already admitted. The read rides the
        // transaction's connection: a deploy waiting on a pooled second one while it holds the locks starves a pool
        // that many deploys share.
        var nowUtc = await clock.GetUtcNowAsync(transaction, ct);

        var results = new List<NamespaceDeployment>(planned.Count);
        foreach (var (registration, descriptors) in planned)
        {
            var ns = registration.NamespaceName;
            var start = started[ns];
            if (!recorded && start.CurrentDeploymentVersion is { } deployedVersion)
            {
                if (!string.Equals(deployedVersion, version, StringComparison.Ordinal) && log.IsEnabled(LogLevel.Information))
                {
                    var detail = $"version {deployedVersion}";
                    ActaLog.StartupDeploySkipped(log, ns, detail);
                }
                continue;
            }

            if (recorded && !force && start.IsDeployed && !string.Equals(start.CurrentDeploymentVersion, version, StringComparison.Ordinal))
            {
                results.Add(new(ns, version, environment, start.CurrentDeploymentVersion, IsOlder: true, [], [], 0, [], [], [], false, []));
                continue;
            }

            var (definitions, undeclared, payloadDrifts, nameDrifts, paused) = await registrar.RegisterAsync(
                registration,
                start.NamespaceId,
                descriptors,
                version,
                nowUtc,
                transaction,
                ct
            );
            await deployments.RecordDeploymentAsync(
                new(
                    transaction,
                    start.NamespaceId,
                    recorded ? version : null,
                    registration.OwnerTeam,
                    registration.Description,
                    start.CurrentDeploymentVersion,
                    force,
                    definitions.Added,
                    definitions.Changed,
                    DurableNameDrift.Summary(nameDrifts)
                ),
                ct
            );
            results.Add(
                new(
                    ns,
                    version,
                    environment,
                    version,
                    IsOlder: false,
                    definitions.Added,
                    definitions.Changed,
                    descriptors.Length - definitions.Added.Count - definitions.Changed.Count,
                    undeclared,
                    payloadDrifts,
                    nameDrifts,
                    ContractDriftPolicy.Refuses(options.Value.ContractDriftMode, force, payloadDrifts, nameDrifts),
                    paused
                )
            );
        }

        return (registered, results);
    }
}
