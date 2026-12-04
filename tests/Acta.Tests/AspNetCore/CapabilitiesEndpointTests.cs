using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// The capabilities read exposes controlsEnabled, provider, schema, engineVersion, the confirmation header name, and the
/// ledger the host holds.
/// </summary>
public sealed class CapabilitiesEndpointTests
{
    /// <summary>
    /// The ledger is the copy the host holds, read from no database: a named ledger's ref, name, aliases and creation, and
    /// an operator's hand edit of the row once the host has restarted.
    /// </summary>
    [Fact]
    public async Task The_ledger_is_the_copy_the_host_holds_until_it_restarts()
    {
        await LedgerAddressEndpointTests.WithSqliteFileAsync(async path =>
        {
            await LedgerAddressEndpointTests.WithSqliteHostAsync(path, "eu", deploys: true, async client =>
            {
                var row = Assert.NotNull(await ReadRowAsync(path));
                var ledger = await LedgerAsync(client);
                Assert.Equal(new LedgerRef(row.LedgerRef).ToString(), ledger["ledgerRef"]!.GetValue<string>());
                Assert.Equal("eu", ledger["ledgerName"]!.GetValue<string>());
                Assert.Empty(Assert.IsType<JsonArray>(ledger["ledgerAliases"]));
                Assert.Equal(DateTime.UnixEpoch.AddMilliseconds(row.CreatedAtMs), ledger["createdAtUtc"]!.GetValue<DateTime>());

                await EditRowAsync(path);
                Assert.Null((await LedgerAsync(client))["displayName"]);
            });

            await LedgerAddressEndpointTests.WithSqliteHostAsync(path, "eu", deploys: true, async client =>
            {
                var ledger = await LedgerAsync(client);
                Assert.Equal(["eu1"], ledger["ledgerAliases"]!.AsArray().Select(alias => alias!.GetValue<string>()));
                Assert.Equal("EMEA production", ledger["displayName"]!.GetValue<string>());
                Assert.Equal("Billing for the EMEA entities.", ledger["description"]!.GetValue<string>());
            });
        });
    }

    /// <summary>A database that was migrated and never deployed to has no ledger row, so its host holds no ledger and answers null.</summary>
    [Fact]
    public async Task The_ledger_is_null_while_the_host_holds_none()
    {
        await LedgerAddressEndpointTests.WithSqliteFileAsync(async path =>
        {
            await SqliteMigrations.ApplyAsync(
                new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString,
                cancellationToken: TestContext.Current.CancellationToken
            );
            await LedgerAddressEndpointTests.WithSqliteHostAsync(path, "eu", deploys: false, async client =>
            {
                Assert.Null(await ReadRowAsync(path));
                var body = await CapabilitiesAsync(client);
                Assert.True(body.ContainsKey("ledger"));
                Assert.Null(body["ledger"]);
            });
        });
    }

    /// <summary>
    /// The API's source-generated context, which has no reflection to fall back on, writes the ledger as jobs deploy --json
    /// prints it, null included, and reads it back.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_generated_context_writes_the_ledger_as_the_deploy_prints_it_and_reads_it_back(bool held)
    {
        var ledger = held
            ? new GetLedgerResponse(
                LedgerRef.New(),
                "eu",
                ["eu1", "emea"],
                "EMEA production",
                "Billing for the EMEA entities.",
                new DateTime(2026, 6, 12, 6, 0, 0, 125, DateTimeKind.Utc)
            )
            : null;
        var json = JsonSerializer.Serialize(
            new GetCapabilitiesResponse(true, "1.0.0", "sqlite", "acta", "X-Acta-Control", ["acta.read"], ledger),
            ActaApiJsonContext.Relaxed.GetCapabilitiesResponse
        );
        var printed = new StringWriter();
        CliOutput.WriteDeploy(printed, ledger, [], dryRun: false, json: true);

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(printed.ToString())!["ledger"], JsonNode.Parse(json)!["ledger"]), json);
        var read = JsonSerializer.Deserialize(json, ActaApiJsonContext.Relaxed.GetCapabilitiesResponse)!.Ledger;
        Assert.Equal(
            (ledger?.LedgerRef, ledger?.LedgerName, ledger?.DisplayName, ledger?.Description, ledger?.CreatedAtUtc),
            (read?.LedgerRef, read?.LedgerName, read?.DisplayName, read?.Description, read?.CreatedAtUtc)
        );
        Assert.Equal(ledger?.LedgerAliases, read?.LedgerAliases);
    }

    [Fact]
    public async Task Capabilities_reports_shape()
    {
        var (app, client) = await TestDashboardHost.StartAsync(o =>
        {
            o.EnableControls = true;
            // Non-default header name proves the value is wired from the options, not hardcoded.
            o.ControlConfirmationHeaderName = "X-Test-Confirm";
        });
        await using var _ = app;
        var res = await client.GetAsync("/acta/api/v1/capabilities", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<CapabilitiesDto>(TestContext.Current.CancellationToken);
        Assert.NotNull(body);
        Assert.True(body!.ControlsEnabled);
        Assert.Equal("sqlite", body.Provider);
        // No provider options registered on the fake host, so the schema falls back to the option default.
        Assert.Equal("acta", body.Schema);
        Assert.Equal("X-Test-Confirm", body.ConfirmationHeader);
        Assert.False(string.IsNullOrWhiteSpace(body.EngineVersion));
        // Without RequirePermissions every route serves whoever reaches it, so the caller holds all four.
        Assert.Equal(["acta.read", "acta.enqueue", "acta.control", "acta.admin"], body.Permissions);
    }

    [Fact]
    public async Task Capabilities_reports_the_configured_schema()
    {
        var (app, client) = await TestDashboardHost.StartAsync(configureBuilder: b =>
            b.Services.AddSingleton(new SqlProviderOptions { Schema = "ops" })
        );
        await using var _ = app;
        var res = await client.GetAsync("/acta/api/v1/capabilities", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<CapabilitiesDto>(TestContext.Current.CancellationToken);
        Assert.NotNull(body);
        Assert.Equal("ops", body!.Schema);
    }

    /// <summary>The read stays mapped with controls off - controlsEnabled:false IS the dashboard's signal.</summary>
    [Fact]
    public async Task Capabilities_responds_with_controls_disabled()
    {
        var (app, client) = await TestDashboardHost.StartAsync(o => o.EnableControls = false);
        await using var _ = app;
        var res = await client.GetAsync("/acta/api/v1/capabilities", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<CapabilitiesDto>(TestContext.Current.CancellationToken);
        Assert.NotNull(body);
        Assert.False(body!.ControlsEnabled);
        Assert.Equal("sqlite", body.Provider);
        Assert.Equal("acta", body.Schema);
        Assert.Equal("X-Acta-Control", body.ConfirmationHeader);
        Assert.False(string.IsNullOrWhiteSpace(body.EngineVersion));
    }

    private static async Task<JsonObject> CapabilitiesAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/acta/api/v1/capabilities", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))!.AsObject();
    }

    private static async Task<JsonObject> LedgerAsync(HttpClient client) =>
        Assert.IsType<JsonObject>((await CapabilitiesAsync(client))["ledger"]);

    // The ledger row's ref and creation in milliseconds, or null when the table is empty.
    private static async Task<(Guid LedgerRef, long CreatedAtMs)?> ReadRowAsync(string path)
    {
        await using var connection = await OpenAsync(path);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ledger_ref, created_at_utc FROM acta_ledgers";
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        return await reader.ReadAsync(TestContext.Current.CancellationToken) ? (reader.GetGuid(0), reader.GetInt64(1)) : null;
    }

    // An operator's hand edit of the ledger row's aliases and display text.
    private static async Task EditRowAsync(string path)
    {
        await using var connection = await OpenAsync(path);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE acta_ledgers SET ledger_aliases = 'eu1', display_name = $name, description = $description";
        command.Parameters.AddWithValue("$name", "EMEA production");
        command.Parameters.AddWithValue("$description", "Billing for the EMEA entities.");
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    private static async Task<SqliteConnection> OpenAsync(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        return connection;
    }

    private sealed record CapabilitiesDto(
        bool ControlsEnabled,
        string EngineVersion,
        string Provider,
        string Schema,
        string ConfirmationHeader,
        string[] Permissions
    );
}
