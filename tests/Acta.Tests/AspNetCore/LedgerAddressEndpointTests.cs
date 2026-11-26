using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Acta.Tests.AspNetCore;

/// <summary>
/// A ref's address over HTTP: the bare ref and an address to the ledger's name or an alias read the target, the @
/// written or escaped, and an address to any other ledger is the 400 whose reasonCode is ledger-mismatch, on a read, a
/// control, and an outbox verb's body alike. These run on the real operations over a throwaway SQLite file whose ledger
/// the host's first deploy names, since the fakes hold no ledger.
/// </summary>
public sealed class LedgerAddressEndpointTests
{
    private const string Namespace = "ledger-address";

    [Fact]
    public async Task The_ledgers_name_and_an_alias_read_the_job_and_another_ledger_is_refused()
    {
        await WithSqliteHostAsync("eu", async (client, path) =>
        {
            var job = await EnqueueAsync(client);

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}")).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}@eu")).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}%40eu")).Status);

            // The host learns an alias added by hand on the first address it does not know.
            await SetAliasesAsync(path, "eu1");
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}@eu1")).Status);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}%40eu1")).Status);
            AssertMismatch(await SendAsync(client, HttpMethod.Get, $"jobs/{job}@zz"), $"{job}@zz", "'eu'");

            AssertMismatch(await SendAsync(client, HttpMethod.Post, $"jobs/{job}@zz/cancel"), $"{job}@zz", "'eu'");
            AssertMismatch(await SendAsync(client, HttpMethod.Post, $"jobs/{job}%40zz/cancel"), $"{job}@zz", "'eu'");
            Assert.Equal("ready", (await SendAsync(client, HttpMethod.Get, $"jobs/{job}")).Body?["status"]?.GetValue<string>());
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, $"jobs/{job}@eu/cancel")).Status);
        });
    }

    [Fact]
    public async Task An_unnamed_ledger_refuses_every_address()
    {
        await WithSqliteHostAsync(ledgerName: null, async (client, _) =>
        {
            var job = await EnqueueAsync(client);

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}")).Status);
            AssertMismatch(await SendAsync(client, HttpMethod.Get, $"jobs/{job}@eu"), $"{job}@eu", "no name");
        });
    }

    /// <summary>
    /// One ref of another ledger refuses an outbox command whole, before its slot is read: a host with no relay answers the
    /// same command without it as not found.
    /// </summary>
    [Theory]
    [InlineData("requeue")]
    [InlineData("discard")]
    public async Task An_outbox_verb_with_one_foreign_ref_is_refused_whole(string verb)
    {
        await WithSqliteHostAsync("eu", async (client, _) =>
        {
            var (bare, own, foreign) = (JobRef.New(), new JobRef(Guid.CreateVersion7(), "eu"), new JobRef(Guid.CreateVersion7(), "zz"));

            AssertMismatch(
                await SendAsync(
                    client,
                    HttpMethod.Post,
                    $"outbox/{Namespace}/{verb}",
                    $$"""{"jobRefs":["{{bare}}","{{own}}","{{foreign}}"]}"""
                ),
                foreign.ToString(),
                "'eu'"
            );
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await SendAsync(client, HttpMethod.Post, $"outbox/{Namespace}/{verb}", $$"""{"jobRefs":["{{bare}}","{{own}}"]}""")).Status
            );
        });
    }

    private static void AssertMismatch((HttpStatusCode Status, JsonNode? Body) answer, string given, string ledger)
    {
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.Equal("Invalid request.", answer.Body?["title"]?.GetValue<string>());
        Assert.Equal(RouteTable.LedgerMismatchReasonCode, answer.Body?["reasonCode"]?.GetValue<string>());
        var detail = answer.Body?["detail"]?.GetValue<string>() ?? "";
        // The message prints the ref bare and names its ledger in words, since a handler's failure message is stored.
        var at = given.IndexOf('@', StringComparison.Ordinal);
        Assert.Contains($"{given[..at]} is addressed to ledger '{given[(at + 1)..]}'", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("@", detail, StringComparison.Ordinal);
        Assert.Contains(ledger, detail, StringComparison.Ordinal);
    }

    // A job due in an hour, so no worker claims it while a test reads it.
    private static async Task<string> EnqueueAsync(HttpClient client)
    {
        var (status, body) = await SendAsync(
            client,
            HttpMethod.Post,
            "jobs",
            $$"""{"jobNamespace":"{{Namespace}}","jobName":"echo","delaySeconds":3600}"""
        );
        Assert.Equal(HttpStatusCode.Created, status);
        return body!["jobRef"]!.GetValue<string>();
    }

    private static async Task SetAliasesAsync(string path, string aliases)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE acta_ledgers SET ledger_aliases = $aliases";
        command.Parameters.AddWithValue("$aliases", aliases);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    // A confirmed call; a GET sends no body.
    private static async Task<(HttpStatusCode Status, JsonNode? Body)> SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string body = "{}"
    )
    {
        using var request = new HttpRequestMessage(method, "/acta/api/v1/" + path)
        {
            Content = method == HttpMethod.Get ? null : new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Acta-Control", "true");
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    private static async Task WithSqliteHostAsync(string? ledgerName, Func<HttpClient, string, Task> act)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-ledger-address-{Guid.NewGuid():N}.db");
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.UseActa(j =>
        {
            j.UseSqlite(o =>
            {
                o.ConnectionString = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
                o.MigrateOnStartup = true;
                o.LedgerName = ledgerName;
            });
            j.Run<TestJobs.TestJobsManifest>(Namespace, ownerTeam: "test");
        });
        builder.Services.Configure<JobsOptions>(o => o.RunSystemJobs = false);
        var app = builder.Build();
        app.MapActa("/acta", o => o.EnableControls = true);
        try
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            await act(app.GetTestClient(), path);
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }
    }
}
