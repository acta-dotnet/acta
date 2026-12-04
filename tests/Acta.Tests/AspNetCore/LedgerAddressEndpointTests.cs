using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Acta.AspNetCore;
using Acta.Sqlite;
using Acta.Tests.Conformance.Testing;
using Acta.Tests.Contracts;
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
    public async Task An_unnamed_ledger_refuses_every_name_and_takes_its_own_ref()
    {
        await WithSqliteHostAsync(ledgerName: null, async (client, _) =>
        {
            var job = await EnqueueAsync(client);
            var own = (await SendAsync(client, HttpMethod.Get, "capabilities")).Body?["ledger"]?["ledgerRef"]?.GetValue<string>();
            var other = LedgerRef.New();

            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}")).Status);
            AssertMismatch(await SendAsync(client, HttpMethod.Get, $"jobs/{job}@eu"), $"{job}@eu", "no name");
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, $"jobs/{job}@{own}")).Status);
            AssertMismatch(await SendAsync(client, HttpMethod.Get, $"jobs/{job}@{other}"), $"{job}@{other}", $"'{own}'");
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

    /// <summary>
    /// A named ledger answers every ref addressed: in each read the document declares, given bare refs, in the enqueue's
    /// body and Location, in an alert's acknowledge and resolve, and in a trigger's root, and so does a CLI read verb on the
    /// same database. Only the outbox quarantine list keeps its refs bare, since its rows are in no ledger yet.
    /// </summary>
    [Fact]
    public async Task A_named_ledger_answers_every_ref_addressed()
    {
        await WithSqliteHostAsync("eu", async (client, path) =>
        {
            var ct = TestContext.Current.CancellationToken;
            var refs = new List<(string Where, string Ref)>();
            var enqueue = $$"""
                {"jobNamespace":"{{Namespace}}","jobName":"echo","delaySeconds":3600,"idempotencyKey":"ck-1",
                "tags":[{"name":"env","value":"test"}]}
                """;
            foreach (var expected in new[] { HttpStatusCode.Created, HttpStatusCode.OK })
            {
                using var response = await PostAsync(client, "jobs", enqueue);
                Assert.Equal(expected, response.StatusCode);
                refs.Add(($"the enqueue's {expected} Location", response.Headers.Location!.OriginalString));
                refs.AddRange(Refs("the enqueue", JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))));
            }

            var job = Bare(refs[0].Ref[(refs[0].Ref.LastIndexOf('/') + 1)..]);
            var signal = await SendAsync(client, HttpMethod.Post, $"jobs/{job}/signals/approval", """{"approved":true}""");
            Assert.Equal(HttpStatusCode.OK, signal.Status);

            // The host's worker runs the probe, which raises and resolves an alert and starts a child.
            var probe = await SendAsync(
                client,
                HttpMethod.Post,
                "jobs",
                $$"""{"jobNamespace":"{{Namespace}}","jobName":"named-ledger-probe"}"""
            );
            var probeRef = Bare(probe.Body!["jobRef"]!.GetValue<string>());
            await SpecWaits.UntilAsync(
                async () =>
                    (await SendAsync(client, HttpMethod.Get, $"jobs/{probeRef}")).Body?["status"]?.GetValue<string>() == "succeeded",
                "the probe did not succeed",
                ct
            );
            var trigger = await SendAsync(client, HttpMethod.Post, $"schedules/{Namespace}/named-ledger-scheduled/daily/trigger", "{}");
            Assert.Equal(HttpStatusCode.OK, trigger.Status);
            refs.AddRange(Refs("the trigger", trigger.Body));

            var workers = await SendAsync(client, HttpMethod.Get, $"workers?jobNamespace={Namespace}");
            var alerts = await SendAsync(client, HttpMethod.Get, $"alerts?jobNamespace={Namespace}");
            var values = new Dictionary<string, string>(OpenApiExamples.RouteValues, StringComparer.Ordinal)
            {
                ["jobRef"] = job,
                ["jobNamespace"] = Namespace,
                ["jobName"] = "named-ledger-scheduled",
                ["scheduleName"] = "daily",
                ["workerRef"] = Bare(workers.Body!["items"]![0]!["workerRef"]!.GetValue<string>()),
                ["alertRef"] = Bare(alerts.Body!["items"]![0]!["alertRef"]!.GetValue<string>()),
            };
            var document = JsonNode.Parse(await ActaOpenApiDocument.GenerateAsync())!;
            foreach (var (route, operations) in document["paths"]!.AsObject())
            {
                if (operations!["get"] is not { } read)
                {
                    continue;
                }

                var (status, body) = await SendAsync(client, HttpMethod.Get, ReadPath(route, read, values));
                if (status == HttpStatusCode.OK && !route.StartsWith("/v1/outbox/{jobNamespace}/quarantined", StringComparison.Ordinal))
                {
                    refs.AddRange(Refs($"GET {route}", body));
                }
            }

            await ControlsAlertAsync("acknowledge");
            await ControlsAlertAsync("resolve");

            async Task ControlsAlertAsync(string verb)
            {
                var (status, body) = await SendAsync(client, HttpMethod.Post, $"alerts/{values["alertRef"]}/{verb}", "{}");
                Assert.Equal(HttpStatusCode.OK, status);
                Assert.Equal(values["alertRef"] + "@eu", body!["alertRef"]!.GetValue<string>());
            }

            var (exitCode, output) = await CliAsync(path, "eu", ["info", job]);
            Assert.Equal(0, exitCode);
            refs.Add(
                (
                    "the CLI's info",
                    output.Split(Environment.NewLine).Single(line => line.StartsWith("job: ", StringComparison.Ordinal))[5..]
                )
            );

            // Every kind of ref was read, so no prefix passes because nothing carried it.
            Assert.All(new[] { JobRef.Prefix, WorkerRef.Prefix, AlertRef.Prefix }, prefix =>
                Assert.Contains(refs, r => r.Ref.Contains(prefix, StringComparison.Ordinal))
            );
            var bare = refs.Where(r => !r.Ref.EndsWith("@eu", StringComparison.Ordinal)).Select(r => $"{r.Where}: {r.Ref}").ToList();
            Assert.True(bare.Count == 0, "answered without the ledger's name:\n" + string.Join("\n", bare));
        });
    }

    // Every ref a body holds: each member named for a ref or for a list of them, and an event's subject that is one.
    private static IEnumerable<(string Where, string Ref)> Refs(string where, JsonNode? node)
    {
        if (node is JsonArray items)
        {
            return items.SelectMany(item => Refs(where, item));
        }

        if (node is not JsonObject members)
        {
            return [];
        }

        var found = new List<(string, string)>();
        foreach (var (name, value) in members)
        {
            var text = value is JsonValue scalar && scalar.TryGetValue<string>(out var s) ? s : null;
            if (
                text is not null
                && ((name.EndsWith("Ref", StringComparison.Ordinal) && name != "ledgerRef") || (name == "subject" && IsRef(text)))
            )
            {
                found.Add(($"{where} {name}", text));
            }
            else if (name.EndsWith("Refs", StringComparison.Ordinal) && value is JsonArray refs)
            {
                found.AddRange(refs.Select(item => ($"{where} {name}", item!.GetValue<string>())));
            }
            else
            {
                found.AddRange(Refs(where, value));
            }
        }

        return found;
    }

    private static bool IsRef(string text) =>
        text.StartsWith(JobRef.Prefix, StringComparison.Ordinal)
        || text.StartsWith(WorkerRef.Prefix, StringComparison.Ordinal)
        || text.StartsWith(AlertRef.Prefix, StringComparison.Ordinal);

    private static string Bare(string address) => address.Split('@')[0];

    // The read's path below the version root, each placeholder and required query parameter set from values.
    private static string ReadPath(string route, JsonNode read, IReadOnlyDictionary<string, string> values)
    {
        var filled = values.Aggregate(route["/v1/".Length..], (path, value) =>
            path.Replace($"{{{value.Key}}}", Uri.EscapeDataString(value.Value), StringComparison.Ordinal)
        );
        var query = (read["parameters"]?.AsArray() ?? [])
            .Where(parameter => parameter?["in"]?.GetValue<string>() == "query" && parameter["required"]?.GetValue<bool>() == true)
            .Select(parameter => parameter!["name"]!.GetValue<string>())
            .Select(name => $"{name}={Uri.EscapeDataString(values[name])}")
            .ToList();
        return query.Count == 0 ? filled : filled + "?" + string.Join('&', query);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/acta/api/v1/" + path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Acta-Control", "true");
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    // A CLI verb run against the host's database, configured for ledgerName, as `jobs` would run it.
    private static async Task<(int ExitCode, string Output)> CliAsync(string path, string ledgerName, string[] args)
    {
        var services = new ServiceCollection();
        ActaServiceCollectionExtensions.CliArgsOverride.Value = () => args;
        try
        {
            services.UseActa(j =>
            {
                j.UseSqlite(o =>
                {
                    o.ConnectionString = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
                    o.LedgerName = ledgerName;
                });
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
            });
        }
        finally
        {
            ActaServiceCollectionExtensions.CliArgsOverride.Value = null;
        }

        await using var provider = services.AddLogging().BuildServiceProvider();
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await provider
            .GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<CliCommandHost>()
            .Single()
            .RunAsync(output, error, TestContext.Current.CancellationToken);
        Assert.True(error.ToString().Length == 0, error.ToString());
        return (exitCode, output.ToString());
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

    // A job due in an hour, so no worker claims it while a test reads it; its ref bare, as a caller may hold it.
    private static async Task<string> EnqueueAsync(HttpClient client)
    {
        var (status, body) = await SendAsync(
            client,
            HttpMethod.Post,
            "jobs",
            $$"""{"jobNamespace":"{{Namespace}}","jobName":"echo","delaySeconds":3600}"""
        );
        Assert.Equal(HttpStatusCode.Created, status);
        return Bare(body!["jobRef"]!.GetValue<string>());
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

    private static Task WithSqliteHostAsync(string? ledgerName, Func<HttpClient, string, Task> act) =>
        WithSqliteFileAsync(path => WithSqliteHostAsync(path, ledgerName, deploys: true, client => act(client, path)));

    /// <summary>Runs <paramref name="act"/> on the path of a throwaway SQLite file, deleted after it.</summary>
    internal static async Task WithSqliteFileAsync(Func<string, Task> act)
    {
        var path = Path.Combine(Path.GetTempPath(), $"acta-ledger-address-{Guid.NewGuid():N}.db");
        try
        {
            await act(path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>
    /// One lifetime of a host over the SQLite file at <paramref name="path"/>. One that <paramref name="deploys"/> migrates
    /// the file as it starts and deploys the test jobs, which gives the database its ledger; one that does not runs no
    /// worker and starts on the file as it is.
    /// </summary>
    internal static async Task WithSqliteHostAsync(string path, string? ledgerName, bool deploys, Func<HttpClient, Task> act)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.UseActa(j =>
        {
            j.UseSqlite(o =>
            {
                o.ConnectionString = new SqliteConnectionStringBuilder { DataSource = path }.ConnectionString;
                o.MigrateOnStartup = deploys;
                o.LedgerName = ledgerName;
            });
            if (deploys)
            {
                j.OverrideNamespace<TestJobs.TestJobsManifest>(Namespace);
                j.AddWorker<TestJobs.TestJobsManifest>(w => w.OwnerTeam = "test");
            }
        });
        builder.Services.Configure<JobsOptions>(o => o.RunSystemJobs = false);
        var app = builder.Build();
        app.MapActa("/acta", o => o.EnableControls = true);
        try
        {
            await app.StartAsync(TestContext.Current.CancellationToken);
            await act(app.GetTestClient());
        }
        finally
        {
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }
}
