using Acta.Dashboard;
using Acta.Tests.AspNetCore.Fakes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// A <see cref="ActaEndpointOptions.MaxReasonMessageLength"/> below 1 would reject every control
/// request the confirmation lets through, so both mapping entry points reject it
/// eagerly (a bootstrap guard: these options are constructed with <c>new()</c>, not through the
/// DI options pipeline).
/// </summary>
public sealed class ActaEndpointOptionsValidationTests
{
    [Fact]
    public async Task MapActa_rejects_non_positive_MaxReasonMessageLength()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.MaxReasonMessageLength = 0)
        );
    }

    [Fact]
    public void MapActaApi_rejects_non_positive_MaxReasonMessageLength()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IJobs>(new FakeJobs());
        var app = builder.Build();

        Assert.Throws<ArgumentOutOfRangeException>(() => app.MapActaApi("/acta/api", o => o.MaxReasonMessageLength = -1));
    }

    [Fact]
    public async Task MapActa_accepts_the_default_MaxReasonMessageLength()
    {
        var (app, _) = await TestDashboardHost.StartAsync();
        await using var _2 = app;
    }

    /// <summary>
    /// A confirmation header a page on any origin may send without a preflight would let a cross-site form confirm a
    /// control, so mapping refuses the five CORS-safelisted request headers in any casing, and an empty name.
    /// </summary>
    [Theory]
    [InlineData("accept")]
    [InlineData("ACCEPT-LANGUAGE")]
    [InlineData("Content-language")]
    [InlineData("content-TYPE")]
    [InlineData("rAnGe")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("X-Acta-Ledger")]
    [InlineData("x-acta-forwarded")]
    public async Task MapActa_rejects_a_confirmation_header_any_page_may_send(string name)
    {
        var thrown = await Assert.ThrowsAsync<ArgumentException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.ControlConfirmationHeaderName = name)
        );

        Assert.Contains("ControlConfirmationHeaderName", thrown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X-Acta-Control")]
    [InlineData("X-Ops-Confirm")]
    public async Task MapActa_accepts_a_confirmation_header_a_page_must_preflight(string name)
    {
        var (app, _) = await TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.ControlConfirmationHeaderName = name);
        await using var _2 = app;
    }

    [Fact]
    public async Task LocalOnly_false_without_authorization_or_acknowledgement_throws()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.LocalOnly = false)
        );
    }

    [Fact]
    public async Task LocalOnly_false_with_an_endpoint_configuration_hook_maps()
    {
        var (app, _) = await TestDashboardHost.StartAsync(configureDashboard: o =>
        {
            o.LocalOnly = false;
            o.ConfigureEndpoints = group => { };
        });
        await using var _2 = app;
    }

    [Fact]
    public async Task LocalOnly_false_with_the_unsafe_acknowledgement_maps()
    {
        var (app, _) = await TestDashboardHost.StartAsync(configureDashboard: o =>
        {
            o.LocalOnly = false;
            o.Advanced.UnsafeAllowAnonymousRemoteAccess = true;
        });
        await using var _2 = app;
    }

    [Fact]
    public async Task MapActa_rejects_non_positive_LedgerRequestTimeout()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerRequestTimeout = TimeSpan.Zero)
        );
    }

    [Fact]
    public async Task MapActa_rejects_LedgerRequestTimeout_above_int_max_milliseconds()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerRequestTimeout = TimeSpan.MaxValue)
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o =>
                o.Advanced.LedgerRequestTimeout = TimeSpan.FromMilliseconds((long)int.MaxValue + 1)
            )
        );

        var (app, _) = await TestDashboardHost.StartAsync(configureDashboard: o =>
            o.Advanced.LedgerRequestTimeout = TimeSpan.FromMilliseconds(int.MaxValue)
        );
        await using var _2 = app;
    }

    [Fact]
    public async Task MapActa_rejects_LedgerHttpHandler_with_auto_redirect_or_cookies()
    {
        using var socketsDefault = new SocketsHttpHandler();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerHttpHandler = socketsDefault)
        );

        using var socketsCookies = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = true };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerHttpHandler = socketsCookies)
        );

        using var clientRedirect = new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerHttpHandler = clientRedirect)
        );

        using var wrapped = new PassThroughDelegatingHandler(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = true });
        await Assert.ThrowsAsync<ArgumentException>(() =>
            TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerHttpHandler = wrapped)
        );

        using var safeSockets = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        var (app1, _) = await TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerHttpHandler = safeSockets);
        await using var _1 = app1;

        using var safeWrapped = new PassThroughDelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        var (app2, _) = await TestDashboardHost.StartAsync(configureDashboard: o => o.Advanced.LedgerHttpHandler = safeWrapped);
        await using var _2 = app2;
    }

    [Fact]
    public void Dashboard_and_endpoint_views_share_one_polymorphic_advanced_instance_and_bind_from_configuration()
    {
        var dashboard = new ActaDashboardOptions();
        ActaEndpointOptions asBase = dashboard;
        Assert.Same(dashboard.Advanced, asBase.Advanced);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["LocalOnly"] = "false",
                    ["EnableControls"] = "true",
                    ["Advanced:UnsafeAllowAnonymousRemoteAccess"] = "true",
                    ["Advanced:RequireControlConfirmation"] = "false",
                    ["Advanced:ControlConfirmationHeaderName"] = "X-Bound-Confirm",
                    ["Advanced:LedgerRequestTimeout"] = "00:00:45",
                    ["Advanced:PropagateLedgerTraceHeaders"] = "true",
                    ["Advanced:AddSecurityHeaders"] = "false",
                }
            )
            .Build();
        config.Bind(dashboard);

        Assert.False(dashboard.LocalOnly);
        Assert.True(dashboard.EnableControls);
        Assert.True(asBase.Advanced.UnsafeAllowAnonymousRemoteAccess);
        Assert.False(asBase.Advanced.RequireControlConfirmation);
        Assert.Equal("X-Bound-Confirm", asBase.Advanced.ControlConfirmationHeaderName);
        Assert.Equal(TimeSpan.FromSeconds(45), asBase.Advanced.LedgerRequestTimeout);
        Assert.True(asBase.Advanced.PropagateLedgerTraceHeaders);
        Assert.False(dashboard.Advanced.AddSecurityHeaders);
    }

    private sealed class PassThroughDelegatingHandler(HttpMessageHandler inner) : DelegatingHandler(inner);
}
