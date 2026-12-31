using System.Data.Common;
using Acta.Testing;
using Acta.Tests.Conformance.Engine.Catalog;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;
using Deployed = (int ExitCode, string[] Lines, string Error, Acta.GetLedgerResponse? Ledger);

namespace Acta.Tests.Conformance.Operations.Ledger;

/// <summary>
/// A ledger spec's schema of its own on every provider, with its <c>ledgers</c> table emptied before each fact, and the
/// processes that deploy into it or start on it: the CLI host and the test host, each with the ledger name or the provider
/// options it is given.
/// </summary>
public abstract class LedgerSpecBase : DeployDurableNamesBase
{
    protected override bool OwnLedger => true;

    protected override async ValueTask AfterInitializeAsync()
    {
        await base.AfterInitializeAsync();
        await Db.From<LedgerEntity>().Where(l => l.Id > 0).DeleteAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Runs <c>jobs deploy</c> with <paramref name="flags"/> as a release's own process deploying one job into
    /// <paramref name="ns"/>, and answers its exit code, its output lines, its error, and the ledger the process holds after.
    /// </summary>
    private protected Task<(int ExitCode, string[] Lines, string Error, GetLedgerResponse? Ledger)> DeployAsync(
        string ns,
        string? ledgerName,
        CancellationToken ct,
        params string[] flags
    ) => DeployAsync(ns, Named(ledgerName), wrap: null, ct, flags);

    /// <summary>The same deploy, from a host whose provider options <paramref name="configure"/> sets.</summary>
    private protected Task<Deployed> DeployAsync(
        string ns,
        Action<SqlProviderOptions> configure,
        CancellationToken ct,
        params string[] flags
    ) => DeployAsync(ns, configure, wrap: null, ct, flags);

    /// <summary>The same deploy, its session wrapped by <paramref name="wrap"/>.</summary>
    private protected Task<Deployed> DeployAsync(
        string ns,
        Action<SqlProviderOptions>? configure,
        Func<IDbSession, IDbSession>? wrap,
        CancellationToken ct,
        params string[] flags
    ) => RunVerbAsync(ns, configure, wrap, ct, ["deploy", .. flags]);

    /// <summary>The same process running <paramref name="args"/>, a verb and its flags, with no worker when <paramref name="ns"/> is null.</summary>
    private protected Task<Deployed> RunVerbAsync(
        string? ns,
        string? ledgerName,
        Func<IDbSession, IDbSession>? wrap,
        CancellationToken ct,
        params string[] args
    ) => RunVerbAsync(ns, Named(ledgerName), wrap, ct, args);

    /// <summary>The same process, its provider options set by <paramref name="configure"/>.</summary>
    private protected async Task<Deployed> RunVerbAsync(
        string? ns,
        Action<SqlProviderOptions>? configure,
        Func<IDbSession, IDbSession>? wrap,
        CancellationToken ct,
        params string[] args
    )
    {
        await using var provider = Build(
            j =>
            {
                if (ns is not null)
                {
                    j.OverrideNamespace<DurableNamesFirstManifest>(ns).AddWorker<DurableNamesFirstManifest>();
                }

                if (configure is not null)
                {
                    j.Services.Configure(configure);
                }

                if (wrap is not null)
                {
                    j.Services.AddSingleton(sp => wrap(sp.GetRequiredService<DbSession>()));
                }
            },
            First,
            ContractDriftMode.Fail,
            args
        );
        var host = provider.GetServices<IHostedService>().OfType<CliCommandHost>().Single();
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await host.RunAsync(output, error, ct);
        return (
            exitCode,
            output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
            error.ToString(),
            provider.GetRequiredService<LedgerRegistry>().Current?.Ledger
        );
    }

    /// <summary>
    /// Two deploys that find the ledger with no row, or with no name: the first holds the ledger lock and has not written
    /// when the second asks for it. SQLite's one writer runs the two one after the other.
    /// </summary>
    private protected Task<(Deployed First, Deployed Second)> DeployTogetherAsync(
        string? firstName,
        string? secondName,
        CancellationToken ct
    ) => DeployTogetherAsync(Named(firstName), Named(secondName), ct);

    /// <summary>The same two deploys, each from a host whose provider options its own action sets.</summary>
    private protected async Task<(Deployed First, Deployed Second)> DeployTogetherAsync(
        Action<SqlProviderOptions>? first,
        Action<SqlProviderOptions>? second,
        CancellationToken ct
    )
    {
        if (Db.Provider == DbProvider.Sqlite)
        {
            return (await DeployAsync(Unique("first"), first, wrap: null, ct), await DeployAsync(Unique("second"), second, wrap: null, ct));
        }

        var locked = new TaskCompletionSource<DbTransaction>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRun = DeployAsync(Unique("first"), first, inner => new HoldingSession(inner, "RegisterLedger", transaction =>
            {
                locked.TrySetResult(transaction);
                return release.Task;
            }), ct);
        Task<Deployed>? secondRun = null;
        try
        {
            var holder = await locked.Task.WaitAsync(SpecWaits.Gate, ct);
            secondRun = DeployAsync(Unique("second"), second, wrap: null, ct);
            var statement = Db.Provider == DbProvider.SqlServer ? "sp_getapplock @p_key" : "pg_advisory_xact_lock(CAST(";
            await LockWaitProbe.WaitAsync(Db, statement, LockWait.ApplicationLock, secondRun, holder, ct);
        }
        finally
        {
            release.TrySetResult();
        }

        return (await firstRun, await secondRun);
    }

    /// <summary>
    /// Starts a test host on the spec's schema, with a worker for <paramref name="ns"/> or with none when it is null. It runs
    /// the start every host runs and deploys as a start under <c>MigrateOnStartup</c> does. <paramref name="lines"/> adds
    /// the host's <c>AddLedger</c> lines.
    /// </summary>
    private protected Task<IActaTestHost> StartHostAsync(
        string? ns,
        string? ledgerName,
        CancellationToken ct,
        Action<IActaBuilder>? lines = null
    ) =>
        ActaTestHost.StartAsync(
            (j, schema) =>
            {
                Fixture.ApplyProvider(j, schema);
                lines?.Invoke(j);
                if (Named(ledgerName) is { } named)
                {
                    j.Services.Configure(named);
                }

                if (ns is not null)
                {
                    j.OverrideNamespace<DurableNamesFirstManifest>(ns).AddWorker<DurableNamesFirstManifest>();
                }
            },
            new ActaTestHostOptions
            {
                Schema = Schema.SchemaName,
                ConfigureServices = static services => services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false),
            },
            ct
        );

    /// <summary>Every row of the spec's own <c>ledgers</c> table, oldest first.</summary>
    private protected async Task<List<LedgerEntity>> ReadLedgersAsync(CancellationToken ct) =>
        [.. (await Db.From<LedgerEntity>().Where(l => l.Id > 0).ToListAsync(ct)).OrderBy(l => l.Id)];

    private static Action<SqlProviderOptions>? Named(string? ledgerName) => ledgerName is null ? null : o => o.LedgerName = ledgerName;

    /// <summary>
    /// Passes every call through to the real session, and runs <paramref name="hold"/> once on the deploy's transaction
    /// when <paramref name="operation"/> reaches it, before its statement runs.
    /// </summary>
    private protected sealed class HoldingSession(IDbSession inner, string operation, Func<DbTransaction, Task> hold) : IDbSession
    {
        private Func<DbTransaction, Task>? _hold = hold;

        public DbProvider Provider => inner.Provider;

        public ISqlDialect Dialect => inner.Dialect;

        public string Schema => inner.Schema;

        public string? LedgerName => inner.LedgerName;

        public Task<DbConnection> OpenConnectionAsync(CancellationToken ct) => inner.OpenConnectionAsync(ct);

        public Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct) => inner.BeginStepTransactionAsync(ct);

        public Task CommitStepTransactionAsync(DbTransaction transaction) => inner.CommitStepTransactionAsync(transaction);

        public Task<T> QueryAsync<T>(
            string stem,
            Action<DbCommand> bind,
            Func<DbDataReader, CancellationToken, Task<T>> read,
            CancellationToken ct
        ) => inner.QueryAsync(stem, bind, read, ct);

        public Task<IReadOnlyList<T>> ExecuteAsync<T>(
            StoreCommand command,
            Action<DbCommand> bind,
            Func<DbDataReader, T> mapRow,
            CancellationToken ct
        ) => inner.ExecuteAsync(command, bind, mapRow, ct);

        public async Task<IReadOnlyList<T>> ExecuteInTransactionAsync<T>(
            DbTransaction transaction,
            StoreCommand command,
            Action<DbCommand> bind,
            Func<DbDataReader, T> mapRow,
            CancellationToken ct
        )
        {
            var hook = command.Operation == operation ? Interlocked.Exchange(ref _hold, null) : null;
            if (hook is not null)
            {
                await hook(transaction);
            }

            return await inner.ExecuteInTransactionAsync(transaction, command, bind, mapRow, ct);
        }

        public Task<T?> ExecuteSingleAsync<T>(
            StoreCommand command,
            Action<DbCommand> bind,
            Func<DbDataReader, T> mapRow,
            CancellationToken ct
        )
            where T : class => inner.ExecuteSingleAsync(command, bind, mapRow, ct);

        public Task ExecuteAsync(StoreCommand command, Action<DbCommand> bind, CancellationToken ct) =>
            inner.ExecuteAsync(command, bind, ct);

        public Task<T> RunInTransactionAsync<T>(
            Func<DbTransaction, CancellationToken, Task<T>> action,
            Func<T, bool> commit,
            CancellationToken ct
        ) => inner.RunInTransactionAsync(action, commit, ct);

        public Task<T> RunWithRetryAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
            inner.RunWithRetryAsync(action, ct);
    }
}
