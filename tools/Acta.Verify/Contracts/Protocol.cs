using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Acta.Verify;

/// <summary>
/// Builds a run's plan from the written standard this executable carries: the harness constants in
/// <c>Protocol/verify.json</c>, the scenario files, and the suites that order them.
/// </summary>
public static class Protocol
{
    public const string Id = "acta-verify/2";

    /// <summary>The default release databases, fastest first: <c>--db all</c> runs them in this order.</summary>
    public static readonly string[] AllProviders = ["pg", "mssql", "sqlite"];

    /// <summary>Every database target Acta Verify knows how to provision and run, in display order.</summary>
    public static readonly string[] KnownProviders =
    [
        "pg",
        "mssql",
        "sqlite",
        "cockroach",
        "yugabyte",
        "cockroach-cluster",
        "yugabyte-cluster",
    ];

    /// <summary>Whether <paramref name="provider"/> speaks the PostgreSQL wire protocol and runs Acta's PostgreSQL store.</summary>
    public static bool IsPostgresProtocol(string provider) =>
        provider is "pg" or "cockroach" or "yugabyte" or "cockroach-cluster" or "yugabyte-cluster";

    /// <summary>Whether <paramref name="provider"/> targets CockroachDB.</summary>
    public static bool IsCockroach(string provider) => provider is "cockroach" or "cockroach-cluster";

    /// <summary>Whether <paramref name="provider"/> targets YugabyteDB.</summary>
    public static bool IsYugabyte(string provider) => provider is "yugabyte" or "yugabyte-cluster";

    /// <summary>Whether <paramref name="provider"/> provisions a multi-node cluster.</summary>
    public static bool IsCluster(string provider) => provider is "cockroach-cluster" or "yugabyte-cluster";

    /// <summary>The Acta storage dialect (<c>pg</c>, <c>mssql</c>, or <c>sqlite</c>) for <paramref name="provider"/>.</summary>
    public static string Dialect(string provider) => IsPostgresProtocol(provider) ? "pg" : provider;

    /// <summary>The durability track label for <paramref name="providers"/>.</summary>
    public static string DurabilityTrack(IEnumerable<string> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var all = providers.ToArray();
        return all.Length > 0 && all.All(IsCluster) ? "multi_node_durable"
            : all.Any(IsCluster) ? "mixed_durable"
            : "single_node_durable";
    }

    public static string Read(string name) => Resource($"Acta.Verify.Protocol.{name}");

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// The plan for <paramref name="suiteName"/> on <paramref name="providers"/>: the suite's scenarios in its order, or
    /// only <paramref name="selected"/> ones, run with the suite's timings and overrides.
    /// </summary>
    public static RunPlan Plan(string suiteName, string[] providers, int seed, string[]? selected = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        if (!ScenarioFiles.SuiteNames().Contains(suiteName, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown suite {suiteName}; choose {string.Join(", ", ScenarioFiles.SuiteNames())}.");
        }
        if (providers.Length == 0 || providers.Any(p => !KnownProviders.Contains(p)))
        {
            throw new ArgumentException($"Choose {string.Join(", ", KnownProviders)}, or all.");
        }
        if (providers.Length != providers.Distinct(StringComparer.Ordinal).Count())
        {
            throw new ArgumentException("Each database may be named at most once.");
        }
        var suite = ScenarioFiles.Suite(suiteName);
        using var constants = JsonDocument.Parse(Read("verify.json"));
        var all = ScenarioFiles.All(suite).ToDictionary(s => s.Id, StringComparer.Ordinal);
        foreach (var scenario in all.Values)
        {
            ScenarioRunner.Validate(scenario);
        }
        if (suite.Scenarios.FirstOrDefault(name => !all.ContainsKey(name)) is { } missing)
        {
            throw new InvalidOperationException($"Suite {suiteName} names {missing}, which is not a scenario.");
        }
        if (selected is { Length: > 0 } && selected.FirstOrDefault(name => !all.ContainsKey(name)) is { } unknown)
        {
            throw new ArgumentException($"Unknown scenario {unknown}; acta-verify list names every one.");
        }
        IEnumerable<string> names = selected is { Length: > 0 }
            ? suite.Scenarios.Where(selected.Contains).Concat(selected.Except(suite.Scenarios))
            : suite.Scenarios;
        return new RunPlan(
            Id,
            StandardHash(),
            $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}",
            suiteName,
            seed,
            providers.Distinct(StringComparer.Ordinal).ToArray(),
            [.. names.Distinct(StringComparer.Ordinal).Select(name => all[name])],
            suite,
            constants.RootElement.Clone()
        );
    }

    /// <summary>
    /// <paramref name="plan"/> with PostgreSQL on the server the operator named. A run never stops that server, so
    /// PostgreSQL skips the scenario that crashes the database, and the plan carries the reason as a file's would.
    /// </summary>
    public static RunPlan OnExternalServer(RunPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        const string reason = "An external server is never stopped; the crash is proved on a database process the run owns.";
        return plan with
        {
            UseExternalServer = true,
            Scenarios =
            [
                .. plan.Scenarios.Select(s =>
                    s.Id == "database-crash"
                        ? s with
                        {
                            Skip = new Dictionary<string, string>(s.Skip, StringComparer.Ordinal) { ["pg"] = reason },
                        }
                        : s
                ),
            ],
        };
    }

    /// <summary>The hash of the whole written standard: the constants, every scenario file, every suite, and the result format.</summary>
    public static string StandardHash() =>
        Hash(
            string.Concat(
                Resources("Acta.Verify.Protocol.")
                    .Concat(Resources("Acta.Verify.Scenarios."))
                    .Concat(Resources("Acta.Verify.Suites."))
                    .Select(r => r + "\n" + Resource(r))
            )
        );

    /// <summary>
    /// Accepts a plan only when it equals what this executable plans for its suite, databases, seed and scenarios. A
    /// replay may differ only in its run id and its database servers.
    /// </summary>
    public static void Validate(RunPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var expected = Plan(plan.SuiteName, [.. plan.Providers], plan.Seed, [.. plan.Scenarios.Select(s => s.Id)]);
        if (plan.UseExternalServer)
        {
            expected = OnExternalServer(expected);
        }
        var comparable = plan with { RunId = expected.RunId, UseComposeServers = expected.UseComposeServers };
        if (
            !JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(comparable, VerifyJson.Default.RunPlan),
                JsonSerializer.SerializeToElement(expected, VerifyJson.Default.RunPlan)
            )
        )
        {
            throw new ArgumentException("Plan differs from what this executable plans for its suite, databases, seed and scenarios.");
        }
    }

    /// <summary>The embedded JSON resources under <paramref name="prefix"/>, in ordinal order.</summary>
    internal static IEnumerable<string> Resources(string prefix) =>
        typeof(Protocol)
            .Assembly.GetManifestResourceNames()
            .Where(r => r.StartsWith(prefix, StringComparison.Ordinal) && r.EndsWith(".json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

    /// <summary>An embedded resource's text with LF line ends, so its hash is the same on every platform.</summary>
    internal static string Resource(string name)
    {
        using var stream = typeof(Protocol).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing resource {name}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
