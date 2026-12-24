using System.Collections.Concurrent;
using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Catalog;

/// <summary>A release whose one job runs the step <c>charge-card</c> at most once and waits for the signal <c>approved</c>.</summary>
public sealed class DurableNamesFirstManifest : IJobManifest
{
    public const string Job = "add-numbers";

    public const string Names =
        """{"manifest":1,"names":[{"kind":"signal","name":"approved"},{"guard":"at-most-once","kind":"step","name":"charge-card"}],"unknown":[]}""";

    public static JobDescriptorManifest Descriptors { get; } = With(Names);

    internal static JobDescriptorManifest With(string names, int extraAttempts = 0) =>
        new(
            "default",
            [
                TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == Job) with
                {
                    DurableNames = names,
                    MaxAttempts = TestJobsManifest.Descriptors.Descriptors.Single(d => d.JobName == Job).MaxAttempts + extraAttempts,
                },
            ]
        );
}

/// <summary>The next release, which renames the step to <c>charge</c>.</summary>
public sealed class DurableNamesRenamedManifest : IJobManifest
{
    public const string Names =
        """{"manifest":1,"names":[{"kind":"signal","name":"approved"},{"guard":"at-most-once","kind":"step","name":"charge"}],"unknown":[]}""";

    public static JobDescriptorManifest Descriptors { get; } = DurableNamesFirstManifest.With(Names);
}

/// <summary>The next release, which runs the step <c>charge-card</c> without its guard.</summary>
public sealed class DurableNamesUnguardedManifest : IJobManifest
{
    public const string Names =
        """{"manifest":1,"names":[{"kind":"signal","name":"approved"},{"kind":"step","name":"charge-card"}],"unknown":[]}""";

    public static JobDescriptorManifest Descriptors { get; } = DurableNamesFirstManifest.With(Names);
}

/// <summary>A release that renames the step and builds another step's name wholly at run time, so it cannot read its steps.</summary>
public sealed class DurableNamesUnreadManifest : IJobManifest
{
    public const string Names =
        """{"manifest":1,"names":[{"kind":"signal","name":"approved"},{"guard":"at-most-once","kind":"step","name":"charge"}],"unknown":["step"]}""";

    public static JobDescriptorManifest Descriptors { get; } = DurableNamesFirstManifest.With(Names);
}

/// <summary>A release that changes the job's attempts and none of its names.</summary>
public sealed class DurableNamesRetriedManifest : IJobManifest
{
    public static JobDescriptorManifest Descriptors { get; } = DurableNamesFirstManifest.With(DurableNamesFirstManifest.Names, 1);
}

/// <summary>A release that changes the job's input type and none of its names.</summary>
public sealed class DurableNamesRetypedManifest : IJobManifest
{
    public static JobDescriptorManifest Descriptors { get; } =
        new("default", [DurableNamesFirstManifest.Descriptors.Descriptors[0] with { InputType = typeof(string) }]);
}

/// <summary>A release that changes the job's input template and none of its names or its contract.</summary>
public sealed class DurableNamesRetemplatedManifest : IJobManifest
{
    public const string Template = """{"left":0,"right":0,"note":""}""";

    public static JobDescriptorManifest Descriptors { get; } =
        new("default", [DurableNamesFirstManifest.Descriptors.Descriptors[0] with { InputTemplateJson = Template }]);
}

/// <summary>A release whose one job, <c>recurring-ping</c>, runs on its schedule.</summary>
public sealed class ScheduledPingManifest : IJobManifest
{
    public const string JobName = "recurring-ping";

    public static JobDescriptorManifest Descriptors { get; } =
        new("default", [.. TestJobsManifest.Descriptors.Descriptors.Where(d => d.JobName == JobName)]);
}

/// <summary>Runs <c>jobs deploy</c> and <c>jobs migrate</c> as a release's own process, as <see cref="DeployVerbSpec"/> does.</summary>
public abstract class DeployDurableNamesBase : ActaStorageTestBase<ConformanceFixture>
{
    internal const string First = "1.0.0+b81d04e";
    internal const string Second = "1.1.0+5c0ffee";

    /// <summary>The deploy warnings every run of this test has logged.</summary>
    private protected ConcurrentQueue<string> Warnings { get; } = new();

    private protected ServiceProvider Build(Action<IActaBuilder> declare, string version, ContractDriftMode mode, params string[] args)
    {
        var services = new ServiceCollection();
        // No arguments is a start under MigrateOnStartup rather than a verb, whatever the test runner's own command line.
        ActaServiceCollectionExtensions.CliArgsOverride.Value = () => args.Length == 0 ? null : args;
        try
        {
            services.AddActa(j =>
            {
                Fixture.ApplyProvider(j, Schema.SchemaName);
                j.AddCli();
                declare(j);
            });
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = null;
        }

        services.Configure<JobsOptions>(o =>
        {
            o.DeploymentVersion = version;
            o.EnvironmentName = "Staging";
            o.Advanced.RunSystemJobs = false;
            o.ContractDriftMode = mode;
        });
        services.AddSingleton<ILogger<CatalogDeployer>>(new WarningLog(Warnings));
        return services.BuildServiceProvider(validateScopes: true);
    }

    private protected async Task<(int ExitCode, string[] Lines, string Error)> RunAsync<TManifest>(
        string ns,
        string version,
        ContractDriftMode mode,
        CancellationToken ct,
        params string[] args
    )
        where TManifest : class, IJobManifest =>
        await RunAsync(j => j.OverrideNamespace<TManifest>(ns).AddWorker<TManifest>(), version, mode, ct, args);

    private protected async Task<(int ExitCode, string[] Lines, string Error)> RunAsync(
        Action<IActaBuilder> declare,
        string version,
        ContractDriftMode mode,
        CancellationToken ct,
        params string[] args
    )
    {
        await using var provider = Build(declare, version, mode, args);
        var host = provider.GetServices<IHostedService>().OfType<CliCommandHost>().Single();
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await host.RunAsync(output, error, ct);
        return (exitCode, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), error.ToString());
    }

    private protected async Task<DefinitionEntity> ReadDefinitionAsync(string ns, CancellationToken ct)
    {
        var namespaceId = (await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == ns).SingleOrDefaultAsync(ct))!.Id;
        return (
            await Db.From<DefinitionEntity>()
                .Where(d => d.NamespaceId == namespaceId && d.DefinitionName == DurableNamesFirstManifest.Job)
                .SingleOrDefaultAsync(ct)
        )!;
    }

    private protected async Task<List<EventEntity>> ReadDeployedEventsAsync(string ns, CancellationToken ct)
    {
        var namespaceId = (await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == ns).SingleOrDefaultAsync(ct))!.Id;
        return
        [
            .. (
                await Db.From<EventEntity>()
                    .Where(e => e.NamespaceId == namespaceId && e.EventCode == EventCode.NamespaceDeployed)
                    .ToListAsync(ct)
            ).InStampOrder(),
        ];
    }

    private sealed class WarningLog(ConcurrentQueue<string> warnings) : ILogger<CatalogDeployer>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
            {
                warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}

/// <summary>
/// The deploy compares a stored job's durable names with the build's: a removed name and a step that lost its
/// at-most-once guard are drift that <see cref="ContractDriftMode.Fail"/> refuses and <c>--force</c> deploys, and a name
/// the build could not read refuses nothing.
/// </summary>
[ConformanceSpec(
    "catalog.deploy-durable-names",
    "A deploy reports changed durable names; Fail refuses a removal or a lost guard",
    Area = "Catalog",
    Contract = "A deploy reports changed durable names, and under Fail refuses a proven removal or a lost at-most-once guard, writing nothing, unless forced."
)]
public sealed class DeployDurableNamesSpec : DeployDurableNamesBase
{
    private static readonly string[] Report = ["    removed  step charge-card", "    added    step charge"];

    [Fact(DisplayName = "A deploy under Fail that removes a step prints the report, exits 1, and writes nothing")]
    public async Task A_deploy_under_fail_that_removes_a_step_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-refused");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        var before = await ReadDefinitionAsync(ns, ct);

        var (exitCode, lines, _) = await RunAsync<DurableNamesRenamedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy");

        Assert.Equal(1, exitCode);
        Assert.Equal(
            [
                $"  changed  {DurableNamesFirstManifest.Job}",
                .. Report,
                "  0 jobs unchanged",
                "  refused: contract drift under ContractDriftMode Fail",
                "the deploy was refused, so nothing was written",
                "use --force to deploy it",
            ],
            lines[2..]
        );
        var after = await ReadDefinitionAsync(ns, ct);
        Assert.Equal((before.Version, DurableNamesFirstManifest.Names), (after.Version, after.Manifest));
        Assert.Single(await ReadDeployedEventsAsync(ns, ct));
    }

    [Fact(DisplayName = "A dry run under Fail exits 1 and says the deploy would be refused")]
    public async Task A_dry_run_under_fail_exits_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-dry-fail");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        var before = await ReadDefinitionAsync(ns, ct);

        var (exitCode, lines, _) = await RunAsync<DurableNamesRenamedManifest>(
            ns,
            Second,
            ContractDriftMode.Fail,
            ct,
            "deploy",
            "--dry-run"
        );

        Assert.Equal(1, exitCode);
        Assert.Equal(["dry run: nothing was written; the deploy would be refused", "use --force to deploy it"], lines[^2..]);

        // With --force the dry run shows what the forced deploy would do, and writes nothing either.
        var forced = await RunAsync<DurableNamesRenamedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy", "--dry-run", "--force");

        Assert.True(forced.ExitCode == 0, forced.Error);
        Assert.Equal("dry run: nothing was written", forced.Lines[^1]);
        Assert.DoesNotContain(forced.Lines, l => l.Contains("refused", StringComparison.Ordinal));
        Assert.Equal(before.Version, (await ReadDefinitionAsync(ns, ct)).Version);
        Assert.Single(await ReadDeployedEventsAsync(ns, ct));
        Assert.Empty(Warnings);
    }

    [Fact(DisplayName = "A deploy warns once, after its commit, that a recurring job stays paused, and a dry run warns of nothing")]
    public async Task A_paused_recurring_job_is_warned_of_by_a_deploy_that_commits()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-paused");
        Assert.Equal(0, (await RunAsync<ScheduledPingManifest>(ns, First, ContractDriftMode.Warn, ct, "deploy")).ExitCode);
        var slot = JobLookup.ById(await ScheduleTestOps.SlotIdAsync(Db, ns, ScheduledPingManifest.JobName, ct));
        Assert.Equal(ControlAction.Applied, (await Services.GetRequiredService<IJobs>().PauseAsync(slot, ct: ct)).Action);

        var dryRun = await RunAsync<ScheduledPingManifest>(ns, First, ContractDriftMode.Warn, ct, "deploy", "--dry-run");

        Assert.True(dryRun.ExitCode == 0, dryRun.Error);
        Assert.Empty(Warnings);

        Assert.Equal(0, (await RunAsync<ScheduledPingManifest>(ns, First, ContractDriftMode.Warn, ct, "deploy")).ExitCode);
        Assert.Contains($"({ns}): recurring job (recurring-ping) is paused", Assert.Single(Warnings), StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A changed input type under Fail is refused with nothing written, and --force deploys it")]
    public async Task A_changed_input_type_under_fail_is_refused_until_forced()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-retyped");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        var before = await ReadDefinitionAsync(ns, ct);

        var (exitCode, lines, _) = await RunAsync<DurableNamesRetypedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy");

        Assert.Equal(1, exitCode);
        Assert.Equal(
            $"    payload  input type {before.InputTypeName} -> System.String",
            Assert.Single(lines, l => l.StartsWith("    ", StringComparison.Ordinal))
        );
        Assert.Equal(before.InputTypeName, (await ReadDefinitionAsync(ns, ct)).InputTypeName);

        var forced = await RunAsync<DurableNamesRetypedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy", "--force");

        Assert.True(forced.ExitCode == 0, forced.Error);
        Assert.Equal("System.String", (await ReadDefinitionAsync(ns, ct)).InputTypeName);
        Assert.Contains(Warnings, w =>
            w.StartsWith("Payload contract drift", StringComparison.Ordinal) && w.Contains(ns, StringComparison.Ordinal)
        );
    }

    [Fact(DisplayName = "A changed input template under Fail is no drift: the deploy rewrites the definition and warns of nothing")]
    public async Task A_changed_input_template_under_fail_is_no_drift()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-retemplated");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        var before = await ReadDefinitionAsync(ns, ct);

        var (exitCode, lines, error) = await RunAsync<DurableNamesRetemplatedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy");

        Assert.True(exitCode == 0, error);
        Assert.Contains($"  changed  {DurableNamesFirstManifest.Job}", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("    ", StringComparison.Ordinal));
        var after = await ReadDefinitionAsync(ns, ct);
        Assert.Equal((before.Version + 1, DurableNamesRetemplatedManifest.Template), (after.Version, after.InputTemplateJson));
        Assert.Empty(Warnings);
    }

    [Fact(DisplayName = "--force deploys the removal under Fail, and the event holds forced and the name changes")]
    public async Task Force_deploys_the_removal_under_fail()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-forced");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);

        var (exitCode, lines, error) = await RunAsync<DurableNamesRenamedManifest>(
            ns,
            Second,
            ContractDriftMode.Fail,
            ct,
            "deploy",
            "--force"
        );

        Assert.True(exitCode == 0, error);
        Assert.Equal(Report, lines.Where(l => l.StartsWith("    ", StringComparison.Ordinal)));
        Assert.Equal(DurableNamesRenamedManifest.Names, (await ReadDefinitionAsync(ns, ct)).Manifest);
        var deployed = (await ReadDeployedEventsAsync(ns, ct))[^1];
        Assert.Equal(
            ("true", $"{DurableNamesFirstManifest.Job}: removed step charge-card, added step charge"),
            (EventDetail(deployed, "forced"), EventDetail(deployed, "nameChanges"))
        );
        Assert.Contains(Warnings, w =>
            w.Contains("(step charge-card)", StringComparison.Ordinal) && w.Contains(ns, StringComparison.Ordinal)
        );
    }

    [Fact(
        DisplayName = "A step that lost its at-most-once guard is refused under Fail with nothing written, and --force deploys it with a warning"
    )]
    public async Task A_lost_guard_under_fail_is_refused_until_forced()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-unguarded");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);

        var (exitCode, lines, _) = await RunAsync<DurableNamesUnguardedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy");

        Assert.Equal(1, exitCode);
        Assert.Equal(
            [
                $"  changed  {DurableNamesFirstManifest.Job}",
                "    weakened step charge-card: at-most-once -> none",
                "  0 jobs unchanged",
                "  refused: contract drift under ContractDriftMode Fail",
                "the deploy was refused, so nothing was written",
                "use --force to deploy it",
            ],
            lines[2..]
        );
        Assert.Equal(DurableNamesFirstManifest.Names, (await ReadDefinitionAsync(ns, ct)).Manifest);
        Assert.Empty(Warnings);

        var forced = await RunAsync<DurableNamesUnguardedManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy", "--force");

        Assert.True(forced.ExitCode == 0, forced.Error);
        Assert.Equal(DurableNamesUnguardedManifest.Names, (await ReadDefinitionAsync(ns, ct)).Manifest);
        var deployed = (await ReadDeployedEventsAsync(ns, ct))[^1];
        Assert.Equal(
            ("true", $"{DurableNamesFirstManifest.Job}: weakened step charge-card"),
            (EventDetail(deployed, "forced"), EventDetail(deployed, "nameChanges"))
        );
        Assert.StartsWith(
            $"At-most-once guard removed from steps of job ({DurableNamesFirstManifest.Job}) in namespace ({ns}): (charge-card).",
            Assert.Single(Warnings, w => w.StartsWith("At-most-once guard removed", StringComparison.Ordinal)),
            StringComparison.Ordinal
        );
    }

    [Fact(DisplayName = "A rollback under Fail deploys the earlier build with --force alone")]
    public async Task A_rollback_under_fail_needs_only_force()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-rollback");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        Assert.Equal(0, (await RunAsync<DurableNamesRenamedManifest>(ns, Second, ContractDriftMode.Warn, ct, "deploy")).ExitCode);

        // The earlier build removes the step the later one added, and it deployed before.
        var (exitCode, lines, error) = await RunAsync<DurableNamesFirstManifest>(
            ns,
            First,
            ContractDriftMode.Fail,
            ct,
            "deploy",
            "--force"
        );

        Assert.True(exitCode == 0, error);
        Assert.Contains("    removed  step charge", lines);
        Assert.Equal(DurableNamesFirstManifest.Names, (await ReadDefinitionAsync(ns, ct)).Manifest);
        Assert.Equal(
            First,
            (await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == ns).SingleOrDefaultAsync(ct))!.DeploymentVersion
        );
    }

    [Fact(DisplayName = "migrate under Fail exits 1 on a removal, and migrate --force deploys it")]
    public async Task Migrate_refuses_a_removal_and_force_deploys_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-migrate");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "migrate")).ExitCode);

        var refused = await RunAsync<DurableNamesRenamedManifest>(ns, Second, ContractDriftMode.Fail, ct, "migrate");
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal(DurableNamesFirstManifest.Names, (await ReadDefinitionAsync(ns, ct)).Manifest);

        var (exitCode, _, error) = await RunAsync<DurableNamesRenamedManifest>(
            ns,
            Second,
            ContractDriftMode.Fail,
            ct,
            "migrate",
            "--force"
        );

        Assert.True(exitCode == 0, error);
        Assert.Equal(DurableNamesRenamedManifest.Names, (await ReadDefinitionAsync(ns, ct)).Manifest);
    }

    [Fact(DisplayName = "migrate --dry-run is a usage error")]
    public async Task Migrate_refuses_a_dry_run()
    {
        var ct = TestContext.Current.CancellationToken;

        var (exitCode, _, error) = await RunAsync<DurableNamesFirstManifest>(
            Unique("names-migrate-dry"),
            First,
            ContractDriftMode.Warn,
            ct,
            "migrate",
            "--dry-run"
        );

        Assert.Equal(64, exitCode);
        Assert.Contains("'--dry-run' is only valid for verb 'deploy'", error, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A second deploy of the same build writes no definition and bumps no version")]
    public async Task A_second_deploy_of_the_same_build_writes_no_definition()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-again");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        var before = await ReadDefinitionAsync(ns, ct);

        var (exitCode, lines, error) = await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy");

        Assert.True(exitCode == 0, error);
        // The shared schema's one ledger, which no deploy in it names.
        Assert.Equal(["ledger (no name)", $"namespace {ns}: {First} (Staging)", "  1 job unchanged"], lines);
        var after = await ReadDefinitionAsync(ns, ct);
        Assert.Equal((before.Version, before.ModifiedAtUtc), (after.Version, after.ModifiedAtUtc));
    }

    [Fact(DisplayName = "A build that cannot read its step names says so and is not refused for the step it no longer lists")]
    public async Task A_build_that_cannot_read_a_kind_says_so_and_is_not_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-unread");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);

        var (exitCode, lines, error) = await RunAsync<DurableNamesUnreadManifest>(ns, Second, ContractDriftMode.Fail, ct, "deploy");

        Assert.True(exitCode == 0, error);
        Assert.Equal(
            [.. Report, "    unknown  step: not every name was read, so compatibility is not established"],
            lines.Where(l => l.StartsWith("    ", StringComparison.Ordinal))
        );
        Assert.Equal(DurableNamesUnreadManifest.Names, (await ReadDefinitionAsync(ns, ct)).Manifest);
    }

    [Fact(
        DisplayName = "A start under MigrateOnStartup with Fail and a removed name or a lost guard throws ContractDriftException and writes nothing"
    )]
    public async Task A_start_under_migrate_on_startup_with_fail_throws()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-startup");
        await using (
            var first = Build(
                j => j.OverrideNamespace<DurableNamesFirstManifest>(ns).AddWorker<DurableNamesFirstManifest>(),
                First,
                ContractDriftMode.Fail
            )
        )
        {
            await first.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct);
        }
        var before = await ReadDefinitionAsync(ns, ct);

        await using var renamed = Build(
            j => j.OverrideNamespace<DurableNamesRenamedManifest>(ns).AddWorker<DurableNamesRenamedManifest>(),
            Second,
            ContractDriftMode.Fail
        );
        var thrown = await Assert.ThrowsAsync<ContractDriftException>(() =>
            renamed.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct)
        );

        Assert.Contains(
            $"namespace '{ns}': {DurableNamesFirstManifest.Job}: removed step charge-card, added step charge. The deploy is refused",
            thrown.Message,
            StringComparison.Ordinal
        );

        await using var unguarded = Build(
            j => j.OverrideNamespace<DurableNamesUnguardedManifest>(ns).AddWorker<DurableNamesUnguardedManifest>(),
            Second,
            ContractDriftMode.Fail
        );
        thrown = await Assert.ThrowsAsync<ContractDriftException>(() =>
            unguarded.GetRequiredService<CatalogDeployer>().DeployUnrecordedAsync(ct)
        );

        Assert.Contains($"{DurableNamesFirstManifest.Job}: weakened step charge-card.", thrown.Message, StringComparison.Ordinal);
        var after = await ReadDefinitionAsync(ns, ct);
        Assert.Equal((before.Version, DurableNamesFirstManifest.Names), (after.Version, after.Manifest));
    }

    [Fact(DisplayName = "When the second of two namespaces is refused, the first one writes nothing either")]
    public async Task A_refusal_in_the_second_namespace_leaves_the_first_unwritten()
    {
        var ct = TestContext.Current.CancellationToken;
        var written = Unique("names-a");
        var refused = Unique("names-b");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(written, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(refused, First, ContractDriftMode.Fail, ct, "deploy")).ExitCode);
        var before = await ReadDefinitionAsync(written, ct);

        // In name order the first namespace's changed definition is written before the second one is refused.
        var (exitCode, lines, _) = await RunAsync(
            j =>
            {
                j.OverrideNamespace<DurableNamesRetriedManifest>(written).AddWorker<DurableNamesRetriedManifest>();
                j.OverrideNamespace<DurableNamesRenamedManifest>(refused).AddWorker<DurableNamesRenamedManifest>();
            },
            Second,
            ContractDriftMode.Fail,
            ct,
            "deploy"
        );

        Assert.Equal(1, exitCode);
        Assert.Contains($"  changed  {DurableNamesFirstManifest.Job}", lines);
        var after = await ReadDefinitionAsync(written, ct);
        Assert.Equal((before.Version, before.MaxAttempts), (after.Version, after.MaxAttempts));
        Assert.Equal(
            First,
            (await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == written).SingleOrDefaultAsync(ct))!.DeploymentVersion
        );
    }
}

/// <summary>
/// The dry run's own collection, with parallelization off, which xUnit runs after every parallel one: on SQLite every spec
/// shares one schema, and the dry run compares every table whole.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DeployDryRunAlone
{
    public const string Name = "deploy-dry-run";
}

/// <summary>A dry run is the real deploy rolled back: every Acta table reads the same after it.</summary>
[ConformanceSpec(
    "catalog.deploy-dry-run",
    "A dry run reports the deploy and changes no row",
    Area = "Catalog",
    Contract = "jobs deploy --dry-run prints what the deploy would do, changes no row in any Acta table, and logs no drift warning."
)]
[Collection(DeployDryRunAlone.Name)]
public sealed class DeployDryRunSpec : DeployDurableNamesBase
{
    // A server keeps the class a schema of its own as well, out of reach of any work a finished spec left running.
    protected override bool OwnSchema => true;

    [Fact(DisplayName = "A dry run names the renamed step, changes no row in any table, logs no warning, and exits 0 under Warn")]
    public async Task A_dry_run_changes_no_row_and_logs_no_warning()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("names-dry");
        Assert.Equal(0, (await RunAsync<DurableNamesFirstManifest>(ns, First, ContractDriftMode.Warn, ct, "deploy")).ExitCode);
        var before = await SnapshotAsync(ct);

        var (exitCode, lines, error) = await RunAsync<DurableNamesRenamedManifest>(
            ns,
            Second,
            ContractDriftMode.Warn,
            ct,
            "deploy",
            "--dry-run"
        );

        Assert.True(exitCode == 0, error);
        Assert.Equal(
            ["    removed  step charge-card", "    added    step charge"],
            lines.Where(l => l.StartsWith("    ", StringComparison.Ordinal))
        );
        Assert.Equal("dry run: nothing was written", lines[^1]);
        var after = await SnapshotAsync(ct);
        Assert.True(
            before.SequenceEqual(after),
            $"The dry run changed rows. Added: {string.Join("; ", after.Except(before))}. Removed: {string.Join("; ", before.Except(after))}."
        );
        Assert.Empty(Warnings);

        // The real deploy warns once, after its commit.
        Assert.Equal(0, (await RunAsync<DurableNamesRenamedManifest>(ns, Second, ContractDriftMode.Warn, ct, "deploy")).ExitCode);
        Assert.Contains("(step charge-card)", Assert.Single(Warnings), StringComparison.Ordinal);
    }

    /// <summary>Every row of every Acta table, the migration history included, each as its table's name and its values.</summary>
    private async Task<List<string>> SnapshotAsync(CancellationToken ct)
    {
        var rows = new List<string>();
        await using var connection = await Db.OpenConnectionAsync(ct);
        foreach (var table in ActaEntitySchema.Entities.Select(e => e.TableName).Append("migrations"))
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {SchemaQualifier.Qualify(Db.Provider, Db.Schema, table)}";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                rows.Add($"{table}: {string.Join("|", values.Select(Text))}");
            }
        }

        rows.Sort(StringComparer.Ordinal);
        return rows;

        // Instants keep their ticks, so a rewrite within the same second still shows.
        static string? Text(object value) =>
            value switch
            {
                byte[] bytes => Convert.ToHexString(bytes),
                DateTime instant => instant.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset instant => instant.ToString("O", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture),
            };
    }
}
