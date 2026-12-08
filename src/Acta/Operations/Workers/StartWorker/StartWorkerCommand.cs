namespace Acta;

/// <summary>
/// Validated worker bootstrap; construct via <see cref="Create"/> so the namespace canonicalization is computed once,
/// identically for every caller. <c>RequiresDeployment</c> false admits the worker whatever versions have deployed in
/// the namespace. <c>LeaseTtlSeconds</c> is the worker's own lease window, which its row's expiry is written from.
/// </summary>
internal sealed class StartWorkerCommand
{
    public readonly string NamespaceName;
    public readonly string HostName;
    public readonly string DeploymentVersion;
    public readonly string? EngineVersion;
    public readonly string? DotnetVersion;
    public readonly int ProcessId;
    public readonly int MaxConcurrentExecutors;
    public readonly int LeaseTtlSeconds;
    public readonly Guid WorkerRef;
    public readonly bool RequiresDeployment;

    public StartWorkerCommand(
        string NamespaceName,
        string HostName,
        string DeploymentVersion,
        string? EngineVersion,
        string? DotnetVersion,
        int ProcessId,
        int MaxConcurrentExecutors,
        int LeaseTtlSeconds,
        Guid WorkerRef,
        bool RequiresDeployment
    )
    {
        this.NamespaceName = NamespaceName;
        this.HostName = HostName;
        this.DeploymentVersion = DeploymentVersion;
        this.EngineVersion = EngineVersion;
        this.DotnetVersion = DotnetVersion;
        this.ProcessId = ProcessId;
        this.MaxConcurrentExecutors = MaxConcurrentExecutors;
        this.LeaseTtlSeconds = LeaseTtlSeconds;
        this.WorkerRef = WorkerRef;
        this.RequiresDeployment = RequiresDeployment;
    }

    public static StartWorkerCommand Create(
        string namespaceName,
        string hostName,
        string deploymentVersion,
        string? engineVersion,
        string? dotnetVersion,
        int processId,
        int maxConcurrentExecutors,
        int leaseTtlSeconds,
        Guid workerRef,
        bool requiresDeployment
    ) =>
        new(
            NameSyntax.Canonicalize(namespaceName, nameof(namespaceName), reserveSystem: true),
            hostName,
            deploymentVersion,
            engineVersion,
            dotnetVersion,
            processId,
            maxConcurrentExecutors,
            leaseTtlSeconds,
            workerRef,
            requiresDeployment
        );
}
