using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Alerting;

/// <summary>
/// Conformance for startup alert channel validation: alerting definitions validate against configured
/// worker startup channels, with Off/Warn/Fail policy preserved. Disabled channels count as configured,
/// but delivery later suppresses alerts to them.
/// </summary>
[ConformanceSpec(
    "alert-channel-validation.configured",
    "Alert channel validation uses startup configuration",
    Area = "Alerts",
    Contract = "Definition AlertChannelName validates against worker startup configuration while Off, Warn, and Fail modes keep their documented behavior."
)]
[Deploys("policy-probe")]
public sealed class AlertChannelValidationSpec : ActaTestBase<ConformanceFixture>
{
    [Fact(DisplayName = "Fail mode rejects a missing configured channel")]
    public async Task Fail_mode_rejects_missing_configured_channel()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InitializeWorkerAsync("acv-fail-" + TestId, AlertChannelValidationMode.Fail, configureOpsChannel: null)
        );

        Assert.Contains("does not configure that channel", ex.Message);
        Assert.Contains("Add w.AddAlertChannel(\"ops\", ...).", ex.Message);
    }

    [Fact(DisplayName = "Warn mode allows a missing configured channel")]
    public async Task Warn_mode_allows_missing_configured_channel()
    {
        await InitializeWorkerAsync("acv-warn-" + TestId, AlertChannelValidationMode.Warn, configureOpsChannel: null);
    }

    [Fact(DisplayName = "Off mode skips missing-channel validation")]
    public async Task Off_mode_skips_missing_channel_validation()
    {
        await InitializeWorkerAsync("acv-off-" + TestId, AlertChannelValidationMode.Off, configureOpsChannel: null);
    }

    [Fact(DisplayName = "Disabled channel counts as configured for validation")]
    public async Task Disabled_channel_counts_as_configured_for_validation()
    {
        await InitializeWorkerAsync("acv-disabled-" + TestId, AlertChannelValidationMode.Fail, configureOpsChannel: w =>
            w.AddAlertChannel("ops", "log", "ops", o => o.Enabled = false)
        );
    }

    private async Task InitializeWorkerAsync(
        string namespaceName,
        AlertChannelValidationMode mode,
        Action<IWorkerBuilder>? configureOpsChannel
    )
    {
        var services = new ServiceCollection();
        services.AddActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            j.OverrideNamespace<JobsOf<AlertChannelValidationSpec>>(namespaceName);
            j.OverrideNamespace<TestJobs.TestJobsManifest>(namespaceName);
            j.AddWorker<JobsOf<AlertChannelValidationSpec>>(configureOpsChannel);
        });
        services.Configure<JobsOptions>(o =>
        {
            o.Advanced.RunSystemJobs = false;
            o.AlertChannelValidationMode = mode;
        });

        using var provider = services.BuildServiceProvider(validateScopes: true);
        var runtime = provider.GetServices<WorkerRuntime>().Single();
        await CatalogTestOps.DeployAndStartAsync(provider, runtime, TestContext.Current.CancellationToken);
    }
}
