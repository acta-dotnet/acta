using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Acta;

/// <summary>
/// CLI-mode hosted service, registered in place of WorkerRuntimeHost when the process starts with
/// the reserved "jobs" argument. Parses and runs the verb during startup, then terminates the
/// process via Environment.Exit so application code after host StartAsync never runs. Skips
/// provider bootstrap and catalog writes: only migrate applies the schema, only migrate and deploy write
/// the declared workers' catalogs, and only the debug verb starts a worker, which reads its catalog. Services
/// resolve after the parse, so migrate and deploy build no worker.
/// </summary>
internal sealed class CliCommandHost(CliInvocation invocation, IServiceProvider services) : IHostedService
{
    /// <summary>
    /// Detects a leading <c>jobs</c> CLI invocation and registers <see cref="CliCommandHost"/> in place of
    /// <c>WorkerRuntimeHost</c>. Referenced only through <see cref="ActaBuilder.AddCli"/> so hosts that do not opt in
    /// trim the CLI cleanly.
    /// </summary>
    internal static bool TryRegister(IServiceCollection services, ActaBuilder builder, bool hub)
    {
        var cliArgs = ActaServiceCollectionExtensions.CliInvocationArgs();
        if (cliArgs is null)
        {
            return false;
        }

        var namespaces = builder.Held.Select(h => h.JobNamespace).Distinct(StringComparer.Ordinal).ToArray();
        services.AddSingleton(new CliInvocation(cliArgs, namespaces));
        services.AddHostedService<CliCommandHost>();

        // A read verb's session opens the database read-only, so a read of a database nothing provisioned reports
        // it missing instead of creating an empty one.
        if (!hub && CliCommandParser.TryParse(cliArgs, out var command, out _) && command.IsRead)
        {
            services
                .AddOptions<SqlProviderOptions>()
                .PostConfigure<ISqlDialect>(static (o, d) => o.ConnectionString = d.ReadOnlyConnectionString(o.ConnectionString));
        }

        return true;
    }

    /// <summary>Runs the verb on the console and exits the process with its exit code.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch (IOException)
        {
            // No attached console (redirected output); the default encoding is fine there.
        }

        var exitCode = await RunAsync(Console.Out, Console.Error, cancellationToken);

        // Flush without the host token: on Ctrl-C it is already cancelled and a token-aware
        // FlushAsync would throw before Environment.Exit, turning exit 130 into a crash.
        await Console.Out.FlushAsync(CancellationToken.None);
        await Console.Error.FlushAsync(CancellationToken.None);
        Environment.Exit(exitCode);
    }

    /// <summary>
    /// Parses the CLI verb, runs the command, and returns the exit code: 0 applied/found, 1 rejected/failed, 2 not found,
    /// 64 usage error, 130 cancelled.
    /// </summary>
    internal async Task<int> RunAsync(TextWriter output, TextWriter error, CancellationToken ct)
    {
        var parsed = CliCommandParser.TryParse(invocation.Args, out var command, out var parseError);

        // Every verb but help reads or writes the host's own ledger, so a hub refuses them all in one line, a mistyped one too.
        if (services.GetService<SelectedProvider>() is null && !(parsed && command.Verb == CliVerb.Help))
        {
            await error.WriteLineAsync(NoLedgerSession.Message);
            return CliCommandRunner.ExitRejected;
        }

        if (!parsed)
        {
            await error.WriteLineAsync(parseError);
            CliOutput.WriteUsage(error, invocation.Namespaces);
            return CliCommandRunner.ExitUsage;
        }

        try
        {
            if (command.Verb == CliVerb.Migrate)
            {
                var (schema, applied) = await services.GetRequiredService<SchemaBootstrap>().MigrateAsync(ct);
                GetLedgerResponse? ledger;
                IReadOnlyList<NamespaceDeployment> deployed;
                try
                {
                    (ledger, deployed) = await services.GetRequiredService<CatalogDeployer>().DeployAsync(command.Force, dryRun: false, ct);
                }
                catch
                {
                    // The schema stays applied whatever the deploy does, so its report comes before the deploy's error.
                    CliOutput.WriteMigrate(output, schema, applied, null, [], command.Json);
                    throw;
                }

                CliOutput.WriteMigrate(output, schema, applied, ledger, deployed, command.Json);
                return deployed.Any(d => d.Refused) ? CliCommandRunner.ExitRejected : CliCommandRunner.ExitOk;
            }

            if (command.Verb == CliVerb.Deploy)
            {
                await services.GetRequiredService<SchemaBootstrap>().PreflightAsync(ct);
                var (ledger, deployed) = await services
                    .GetRequiredService<CatalogDeployer>()
                    .DeployAsync(command.Force, command.DryRun, ct);
                CliOutput.WriteDeploy(output, ledger, deployed, command.DryRun, command.Json);
                return deployed.Any(d => d.Refused) ? CliCommandRunner.ExitRejected : CliCommandRunner.ExitOk;
            }

            var runner = new CliCommandRunner(
                services.GetRequiredService<IJobs>(),
                services.GetServices<WorkerRuntime>().ToArray(),
                invocation.Namespaces,
                output,
                error,
                ledgers: services.GetService<LedgerRegistry>(),
                clock: services.GetService<IClockOperations>(),
                serializers: services.GetService<IJobPayloadSerializerRegistry>(),
                operations: services.GetService<JobsOperations>(),
                routing: services.GetService<JobRequestRouting>()
            );
            return await runner.RunAsync(command, ct);
        }
        catch (OperationCanceledException)
        {
            return CliCommandRunner.ExitCancelled;
        }
        catch (LedgerMismatchException ex)
        {
            // A target addressed to another ledger is the operator's input, refused as a malformed one is.
            await error.WriteLineAsync(ex.Message);
            return CliCommandRunner.ExitUsage;
        }
        catch (Exception ex) when (command.IsRead && services.GetService<ISqlDialect>()?.IsSchemaMissing(ex) == true)
        {
            await error.WriteLineAsync("not provisioned; run `<app> jobs migrate`");
            return CliCommandRunner.ExitRejected;
        }
        catch (Exception ex)
        {
            await error.WriteLineAsync(string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message);
            return CliCommandRunner.ExitRejected;
        }
    }

    /// <summary>No-op: the process exits inside StartAsync.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
