using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// Standalone hostless Acta runtime for console tools, desktop apps, and scripts that do not run
/// <c>Microsoft.Extensions.Hosting</c>. Starts schema bootstrap and any registered workers on
/// <see cref="StartAsync"/> and drains them cleanly on <see cref="StopAsync"/> or disposal.
/// </summary>
public sealed class ActaHost : IAsyncDisposable
{
    private static readonly TimeSpan DefaultDisposeTimeout = TimeSpan.FromSeconds(30);

    private readonly ServiceProvider _services;
    private readonly WorkerRuntimeHost? _workerHost;
    private readonly CancellationTokenSource _lifetimeCts;
    private readonly CancellationTokenSource _drainCts = new();
    private readonly ActaLog.NonThrowingLogger? _log;
    private readonly Lock _stopGate = new();
    private Task? _drainTask;
    private bool _disposed;
    private Exception? _runtimeFault;

    internal TimeSpan DisposeTimeout { get; set; } = DefaultDisposeTimeout;

    private ActaHost(ServiceProvider services, WorkerRuntimeHost? workerHost, CancellationTokenSource lifetimeCts)
    {
        _services = services;
        _workerHost = workerHost;
        _lifetimeCts = lifetimeCts;
        if (services.GetService<ILoggerFactory>() is { } loggerFactory and not NullLoggerFactory)
        {
            _log = new ActaLog.NonThrowingLogger(loggerFactory.CreateLogger<ActaHost>());
        }
        ObserveRuntimeFault();
    }

    /// <summary>The public surface: enqueue, reads, controls, and every other domain group.</summary>
    public IJobs Jobs => _services.GetRequiredService<IJobs>();

    /// <summary>The host's service provider for resolving application services registered alongside Acta.</summary>
    public IServiceProvider Services => _services;

    /// <summary>The first background runtime exception observed from <c>WorkerRuntimeHost.ExecuteTask</c>, if any.</summary>
    internal Exception? RuntimeFault => Volatile.Read(ref _runtimeFault);

    /// <summary>
    /// Builds and starts a standalone Acta host. Disposes the underlying container if startup fails.
    /// The <paramref name="ct"/> token bounds startup initialization only; steady-state workers run until
    /// <see cref="StopAsync"/> or <see cref="DisposeAsync"/>.
    /// </summary>
    public static async Task<ActaHost> StartAsync(
        Action<IActaBuilder> configure,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(configure);

        var provider = BuildServiceProvider(configure, configureServices);
        var lifetimeCts = new CancellationTokenSource();
        try
        {
            provider.GetService<IStartupValidator>()?.Validate();

            var workerHost = provider.GetServices<IHostedService>().OfType<WorkerRuntimeHost>().FirstOrDefault();
            if (workerHost is not null)
            {
                await workerHost.StartStandaloneAsync(ct, lifetimeCts.Token);
            }

            return new ActaHost(provider, workerHost, lifetimeCts);
        }
        catch
        {
            lifetimeCts.Dispose();
            await provider.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Applies pending Acta schema migrations and deploys declared worker catalogs for a standalone host, returning the
    /// applied migrations and per-namespace outcomes, and throwing <see cref="ContractDriftException"/> when contract drift
    /// under <see cref="ContractDriftMode.Fail"/> refuses it without <paramref name="force"/>.
    /// </summary>
    public static async Task<ActaDeployment> MigrateAsync(
        Action<IActaBuilder> configure,
        bool force = false,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(configure);

        await using var provider = BuildServiceProvider(configure, configureServices);
        return await provider.MigrateActaAsync(force, ct);
    }

    /// <summary>
    /// Checks migration-history preflight and deploys declared worker catalogs for a standalone host, returning the
    /// per-namespace outcomes and throwing <see cref="ContractDriftException"/> when contract drift under
    /// <see cref="ContractDriftMode.Fail"/> refuses it without <paramref name="force"/>.
    /// </summary>
    public static async Task<ActaDeployment> DeployAsync(
        Action<IActaBuilder> configure,
        bool force = false,
        bool dryRun = false,
        Action<IServiceCollection>? configureServices = null,
        CancellationToken ct = default
    )
    {
        ArgumentNullException.ThrowIfNull(configure);

        await using var provider = BuildServiceProvider(configure, configureServices);
        return await provider.DeployActaAsync(force, dryRun, ct);
    }

    private static ServiceProvider BuildServiceProvider(Action<IActaBuilder> configure, Action<IServiceCollection>? configureServices)
    {
        var services = new ServiceCollection();
        services.AddActa(configure);
        configureServices?.Invoke(services);
        services.TryAddSingleton<ILoggerFactory, NullLoggerFactory>();
        services.TryAdd(ServiceDescriptor.Singleton(typeof(ILogger<>), typeof(NullLogger<>)));
        services.TryAddSingleton<IHostApplicationLifetime, StandaloneApplicationLifetime>();

        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>
    /// Drains and stops all running workers gracefully. Safe to call concurrently or more than once; concurrent
    /// callers await the same in-flight drain. Throws if a background worker runtime faulted before stop.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        var drain = StartDrain();
        try
        {
            await drain.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            CancelDrain();
            throw;
        }

        if (Volatile.Read(ref _runtimeFault) is { } fault)
        {
            ExceptionDispatchInfo.Capture(fault).Throw();
        }
    }

    /// <summary>Stops the host if still running, waits for any in-flight drain, and disposes its service provider.</summary>
    public async ValueTask DisposeAsync()
    {
        var drain = StartDrain();
        try
        {
            using var timeout = new CancellationTokenSource(DisposeTimeout);
            try
            {
                await drain.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                CancelDrain();
                await drain.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            lock (_stopGate)
            {
                _disposed = true;
            }
            _drainCts.Dispose();
            _lifetimeCts.Dispose();
            await _services.DisposeAsync();
        }
    }

    private Task StartDrain()
    {
        lock (_stopGate)
        {
            return _drainTask ??= DrainCoreAsync();
        }
    }

    private void CancelDrain()
    {
        lock (_stopGate)
        {
            if (!_disposed)
            {
                _drainCts.Cancel();
            }
        }
    }

    private async Task DrainCoreAsync()
    {
        try
        {
            if (_workerHost is not null)
            {
                await _workerHost.StopAsync(_drainCts.Token);
            }
        }
        finally
        {
            await _lifetimeCts.CancelAsync();
        }
    }

    private void ObserveRuntimeFault()
    {
        if (_workerHost?.ExecuteTask is not { } executeTask)
        {
            return;
        }

        _ = executeTask.ContinueWith(
            static (task, state) => ((ActaHost)state!).OnRuntimeFaulted(task.Exception!),
            this,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private void OnRuntimeFaulted(AggregateException aggregate)
    {
        var fault = aggregate.Flatten().InnerExceptions is [{ } single] ? single : aggregate.Flatten();
        Interlocked.CompareExchange(ref _runtimeFault, fault, null);

        if (_log is not null)
        {
            ActaLog.RuntimeHostFaulted(_log, fault);
            return;
        }

        var message = $"ActaHost background worker runtime faulted; workers are no longer running: {fault}";
        Trace.TraceError(message);
        try
        {
            Console.Error.WriteLine(message);
        }
        catch (IOException)
        {
            // Standard error may be closed or redirected to a broken pipe during host teardown.
        }
        catch (ObjectDisposedException)
        {
            // Standard error writer was already disposed.
        }
    }

    private sealed class StandaloneApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() { }
    }
}
