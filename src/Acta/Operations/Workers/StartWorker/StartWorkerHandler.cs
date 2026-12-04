namespace Acta;

/// <summary><see cref="WorkersOperations.StartWorkerAsync"/>: one round trip; null when the namespace is absent.</summary>
internal sealed class StartWorkerHandler(IDbSession session)
{
    public Task<StartWorkerResponse?> HandleAsync(StartWorkerCommand command, CancellationToken ct) =>
        session.ExecuteSingleAsync(
            new StoreCommand("StartWorker"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, command.NamespaceName);
                cmd.Add(session.Dialect, ActaSchema.Worker.DeploymentVersion, command.DeploymentVersion);
                cmd.Add(session.Dialect, ActaSchema.Sql.RequiresDeployment, command.RequiresDeployment);
                cmd.Add(session.Dialect, ActaSchema.Worker.HostName, command.HostName);
                cmd.Add(session.Dialect, ActaSchema.Worker.EngineVersion, command.EngineVersion);
                cmd.Add(session.Dialect, ActaSchema.Worker.DotnetVersion, command.DotnetVersion);
                cmd.Add(session.Dialect, ActaSchema.Worker.ProcessId, command.ProcessId);
                cmd.Add(session.Dialect, ActaSchema.Worker.MaxConcurrentExecutors, command.MaxConcurrentExecutors);
                cmd.Add(session.Dialect, ActaSchema.Sql.LeaseTtlSeconds, command.LeaseTtlSeconds);
                cmd.Add(session.Dialect, ActaSchema.Worker.WorkerRef, command.WorkerRef);
            },
            DbProjectionResolver.Resolve<StartWorkerResponse>(),
            ct
        );
}
