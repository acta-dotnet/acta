using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Acta.Verify;

public static class VerifyCommand
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        using var interrupted = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            interrupted.Cancel();
        };
        Console.CancelKeyPress += handler;
        try
        {
            return await DispatchAsync(args, interrupted.Token);
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 3;
        }
        catch (Exception ex)
        {
            var cause = ex.GetBaseException();
            await Console.Error.WriteLineAsync($"Acta Verify could not complete the command ({cause.GetType().Name}: {cause.Message}).");
            return 3;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static async Task<int> DispatchAsync(string[] args, CancellationToken ct)
    {
        using var parentLifetime = ParentLifetime.ForInternalRole(args);
        if (args is ["--effects"])
        {
            await EffectService.ServeAsync(
                Environment.GetEnvironmentVariable("ACTA_VERIFY_EFFECTS")!,
                Environment.GetEnvironmentVariable("ACTA_VERIFY_EFFECTS_TOKEN")!,
                Environment.GetEnvironmentVariable("ACTA_VERIFY_EFFECTS_STORE")!,
                ct
            );
            return 0;
        }
        if (args is ["--worker"])
        {
            if (Environment.GetEnvironmentVariable("ACTA_VERIFY_OWNER") is not { Length: 32 })
            {
                return 3;
            }
            using var host = await RuntimeHost.StartAsync(
                Environment.GetEnvironmentVariable("ACTA_VERIFY_PROVIDER")!,
                Environment.GetEnvironmentVariable("ACTA_VERIFY_CONNECTION")!,
                Environment.GetEnvironmentVariable("ACTA_VERIFY_SCHEMA")!,
                true,
                false,
                ct,
                Environment.GetEnvironmentVariable("ACTA_VERIFY_INJECT_OPERATION") is { } operation
                    ? new StoreInjection(
                        operation,
                        Environment.GetEnvironmentVariable("ACTA_VERIFY_INJECT_BOUNDARY")!,
                        Environment.GetEnvironmentVariable("ACTA_VERIFY_INJECT_LOSE_REPLY") == "1",
                        long.TryParse(
                            Environment.GetEnvironmentVariable("ACTA_VERIFY_INJECT_JOB_ID"),
                            CultureInfo.InvariantCulture,
                            out var jobId
                        )
                            ? jobId
                            : null
                    )
                    : null,
                executors: Environment.GetEnvironmentVariable("ACTA_VERIFY_EXECUTORS") is { } executors
                    ? int.Parse(executors, CultureInfo.InvariantCulture)
                    : null,
                heartbeatSeconds: Environment.GetEnvironmentVariable("ACTA_VERIFY_HEARTBEAT_SECONDS") is { } heartbeat
                    ? int.Parse(heartbeat, CultureInfo.InvariantCulture)
                    : null,
                workerNamespace: Environment.GetEnvironmentVariable("ACTA_VERIFY_NAMESPACE"),
                redis: Environment.GetEnvironmentVariable("ACTA_VERIFY_REDIS")
            );
            var settings = WorkerSettings.From(host.Services.GetRequiredService<IOptions<JobsOptions>>().Value);
            Console.WriteLine(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"ACTA_VERIFY_SETTINGS {settings.Executors} {settings.HeartbeatSeconds} {settings.LeaseSeconds} {settings.SafetyPollMs} {settings.DeadAfterSeconds}"
                )
            );
            Console.WriteLine("ACTA_VERIFY_READY");
            var stopRequested = false;
            async Task<int> CommandsAsync()
            {
                while (await Console.In.ReadLineAsync(ct) is { } command)
                {
                    if (command == "ACTA_VERIFY_STOP")
                    {
                        stopRequested = true;
                        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        shutdown.CancelAfter(TimeSpan.FromSeconds(10));
                        await host.StopAsync(shutdown.Token);
                        // A stop that leaves an attempt registered did not drain, whatever the host answered.
                        return host.Services.GetServices<WorkerRuntime>().Sum(runtime => runtime.InFlightCount) == 0 ? 0 : 5;
                    }
                }
                return 0;
            }
            var commands = CommandsAsync();
            // A host that stops without being asked had a worker pipeline fault; the process exits, so the controller
            // counts the worker gone, as it counts an in-process worker whose host stops.
            var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            await Task.WhenAny(commands, Task.Delay(Timeout.Infinite, stopping));
            return commands.IsCompleted || stopRequested ? await commands : 4;
        }
        if (args is [] or ["--help"] or ["-h"])
        {
            Console.WriteLine(
                """
                Acta Verify runs the written scenarios in Scenarios/ and judges them by the rules in README.md.
                  acta-verify quick|check|release [--db DB[,DB...]|all] [--scenario NAME]... [--seed N] [--output DIR] [--use-compose-servers] [--dry-run]
                    DB: pg, mssql, sqlite, cockroach, yugabyte, cockroach-cluster, yugabyte-cluster (all = pg,mssql,sqlite)
                    quick: a few minutes while changing code; check: every scenario, short; release: the certification record
                    ACTA_VERIFY_PG, when set, is the administration connection string of a PostgreSQL server of your own: pg runs there, with no Docker
                  acta-verify run NAME... [--suite quick|check|release] [same options]: the named scenarios, with the release suite's timings unless --suite says otherwise
                  acta-verify list: every scenario's title and question
                  acta-verify replay PLAN [--output DIR]: run a bundle's resolved-plan.json again
                  acta-verify report RUN_DIRECTORY
                  acta-verify compare BEFORE_DIRECTORY AFTER_DIRECTORY
                  acta-verify publish RUN_DIRECTORY [--rerun RUN_DIRECTORY]... --to FILE
                  acta-verify cleanup [--yes]: list Verify's leftover containers, processes and databases; --yes removes them
                  acta-verify learn: run every how-to's program, one at a time, and check each prints what learn/runs.json awaits
                """
            );
            return 0;
        }
        if (args is ["list"])
        {
            foreach (var group in ScenarioFiles.All(null).GroupBy(s => s.Group))
            {
                Console.WriteLine($"{group.Key}:");
                foreach (var scenario in group)
                {
                    Console.WriteLine($"  {scenario.Id}: {scenario.Title}\n    {scenario.Question}");
                }
            }
            return 0;
        }
        if (args is ["report", var directory])
        {
            var result = File.Exists(Path.Combine(directory, "result.json"))
                ? Load(directory)
                : EvidenceRecovery.FinalizeInterrupted(directory);
            Console.WriteLine($"{result.Status}: {Path.GetFullPath(Path.Combine(directory, "report.html"))}");
            return Verdicts.ExitCode(result.Status, result.HarnessError);
        }
        if (args is ["learn"])
        {
            return await LearnRuns.RunAsync(ct);
        }
        if (args is ["cleanup"] or ["cleanup", "--yes"])
        {
            return await OwnedProvider.CleanupAsync(args is [_, "--yes"], ct);
        }
        if (args is ["compare", var baseline, var candidate])
        {
            return BundleComparison.Write(baseline, candidate);
        }
        if (args is ["publish", var source, .. var publishArgs] && PublishTarget(publishArgs) is var (target, rerunDirectories))
        {
            // A bundle is rendered afresh by this build; a Markdown record already published renders its site page only.
            var markdown =
                Directory.Exists(source) ? await PublishedReportAsync(source, rerunDirectories, ct)
                : rerunDirectories.Length > 0
                    ? throw new ArgumentException("--rerun needs a run directory to publish, not a Markdown record.")
                : File.ReadAllText(source);
            var record = Path.GetFullPath(target);
            Directory.CreateDirectory(Path.GetDirectoryName(record)!);
            File.WriteAllText(record, markdown.Replace("\r\n", "\n", StringComparison.Ordinal));
            // The site sits beside docs/, and the record lives in docs/reference/: two folders up, or one for a record
            // written straight into a docs/ folder.
            var folder = Path.GetDirectoryName(record)!;
            var site = new[] { Path.Combine(folder, "..", "..", "site"), Path.Combine(folder, "..", "site") }
                .Select(Path.GetFullPath)
                .FirstOrDefault(Directory.Exists);
            if (site is not null)
            {
                File.WriteAllText(
                    Path.Combine(site, "benchmark.html"),
                    Report.SitePage(markdown, File.ReadAllText(Path.Combine(site, "start.html")))
                );
            }
            Console.WriteLine($"Published {record}{(site is not null ? $" and {Path.Combine(site, "benchmark.html")}" : "")}.");
            return 0;
        }
        string? suite = null;
        var db = "all";
        var output = Path.Combine("artifacts", "verify");
        var seed = 1729;
        var useComposeServers = false;
        var dryRun = false;
        List<string> scenarios = [];
        RunPlan? replay = null;
        var start = 1;
        switch (args)
        {
            case ["replay", var planFile, ..]:
                replay = JsonSerializer.Deserialize(File.ReadAllText(planFile), VerifyJson.Default.RunPlan)
                    ?? throw new ArgumentException("Invalid plan.");
                if (replay.ProtocolSha256 != Protocol.StandardHash())
                {
                    throw new ArgumentException("The plan was written by a build with other scenario files; replay it with that build.");
                }
                start = 2;
                break;
            case [var name, ..] when ScenarioFiles.SuiteNames().Contains(name):
                suite = args[0];
                break;
            case ["run", ..]:
                suite = "release";
                for (; start < args.Length && !args[start].StartsWith("--", StringComparison.Ordinal); start++)
                {
                    scenarios.Add(args[start]);
                }
                if (scenarios.Count == 0)
                {
                    throw new ArgumentException("Name the scenarios to run; acta-verify list names every one.");
                }
                break;
            default:
                throw new ArgumentException("Unknown command: " + args[0] + ". acta-verify --help lists the commands.");
        }
        for (var i = start; i < args.Length; i++)
        {
            if (replay is not null && args[i] != "--output")
            {
                throw new ArgumentException("Replay runs the frozen plan; only --output may be overridden.");
            }
            switch (args[i])
            {
                case "--db":
                    db = Value(args, ref i);
                    break;
                case "--seed":
                    seed = int.Parse(Value(args, ref i), CultureInfo.InvariantCulture);
                    break;
                case "--output":
                    output = Value(args, ref i);
                    break;
                case "--scenario":
                    scenarios.Add(Value(args, ref i));
                    break;
                case "--suite" when args[0] == "run":
                    suite = Value(args, ref i);
                    break;
                case "--use-compose-servers":
                    useComposeServers = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    throw new ArgumentException("Unknown option: " + args[i]);
            }
        }
        var providers = db == "all" ? Protocol.AllProviders : db.Split(',', StringSplitOptions.TrimEntries);
        var plan = replay is null
            ? Protocol.Plan(suite!, providers, seed, [.. scenarios]) with
            {
                UseComposeServers = useComposeServers,
            }
            : replay with
            {
                RunId = $"{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}",
            };
        if (replay is null && plan.Providers.Contains("pg") && OwnedProvider.ExternalServer("pg") is not null)
        {
            if (plan.UseComposeServers)
            {
                throw new ArgumentException("ACTA_VERIFY_PG and --use-compose-servers each name a pg server; choose one.");
            }
            plan = Protocol.OnExternalServer(plan);
        }
        if (plan.UseComposeServers && plan.Providers.Any(p => Protocol.IsCockroach(p) || Protocol.IsYugabyte(p)))
        {
            throw new ArgumentException("--use-compose-servers is only supported for pg and mssql.");
        }
        // A replay runs a plan another process wrote; this build must plan exactly the same.
        if (replay is not null)
        {
            Protocol.Validate(plan);
        }
        if (dryRun)
        {
            Console.WriteLine(DryRun.Describe(plan, output));
            return 0;
        }
        if (!await CleanStart.CheckAsync(plan.MeasurementGatesVerdict, ct))
        {
            return 3;
        }
        // The same command against the same output continues the run a crash or a stop interrupted there.
        return replay is null && RunResume.Find(output, plan) is { } interrupted
            ? await SuiteRunner.RunAsync(plan with { RunId = interrupted }, output, ct, resume: true)
            : await SuiteRunner.RunAsync(plan, output, ct);
    }

    private static string Value(string[] args, ref int index) =>
        ++index < args.Length && !args[index].StartsWith("--", StringComparison.Ordinal)
            ? args[index]
            : throw new ArgumentException("Missing option value.");

    private static RunResult Load(string directory) => BundleVerifier.Load(directory);

    /// <summary>
    /// The target of a publish and the reruns it carries: <c>--rerun DIR</c> any number of times, <c>--to FILE</c> once.
    /// Null when the arguments say anything else, so the usage prints.
    /// </summary>
    private static (string Target, string[] Reruns)? PublishTarget(string[] args)
    {
        string? target = null;
        List<string> reruns = [];
        if (args.Length % 2 != 0)
        {
            return null;
        }
        for (var i = 0; i < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--to" when target is null:
                    target = args[i + 1];
                    break;
                case "--rerun":
                    reruns.Add(args[i + 1]);
                    break;
                default:
                    return null;
            }
        }
        return target is null ? null : (target, reruns.ToArray());
    }

    /// <summary>A bundle's report with its reruns, each refused for the reason <see cref="Refusal"/> gives.</summary>
    private static async Task<string> PublishedReportAsync(string source, string[] rerunDirectories, CancellationToken ct)
    {
        var result = Load(source);
        var plan = PlanOf(source);
        var reruns = new List<RunResult>();
        var databases = new List<RunResult>();
        foreach (var directory in rerunDirectories)
        {
            var rerun = Load(directory);
            var rerunPlan = PlanOf(directory);
            var (commit, again) = (result.Provenance.SourceCommit, rerun.Provenance.SourceCommit);
            var sameEngine = commit == again || await SameEngineAsync(commit, again, ct);
            var refusal = Refusal(result, plan, MachineOf(source), rerun, rerunPlan, MachineOf(directory), sameEngine);
            if (refusal is not null)
            {
                throw new ArgumentException($"The rerun {rerun.RunId} {refusal}");
            }
            (Whole(plan, rerunPlan) ? databases : reruns).Add(rerun);
        }
        // A rerun of missed floors ran the run's commit; it says nothing of a database that a later commit's rerun stands for.
        var replaced = databases.SelectMany(r => r.Scope.RequestedProviders).ToHashSet(StringComparer.Ordinal);
        if (reruns.FirstOrDefault(r => r.Scope.RequestedProviders.Any(replaced.Contains)) is { } overlap)
        {
            throw new ArgumentException(
                $"The rerun {overlap.RunId} ran missed floors on a database that a rerun of the whole suite stands for; publish one or the other."
            );
        }
        return Report.Markdown(source, result, reruns, databases);
    }

    /// <summary>
    /// Why <paramref name="rerun"/> may not stand in the published record of <paramref name="run"/>, or null when it may.
    /// Every rerun runs the run's protocol under its suite. A rerun of the whole suite stands for the run on the databases
    /// it ran: it passed there, on the run's machine, on a commit with the same engine (CONTRIBUTING's "Two commits" lets
    /// it change Verify and the tests), neither build with uncommitted changes, and it never stands for a database where
    /// the run found a failure other than a missed floor. Any other rerun runs missed floors again, on the run's own commit.
    /// </summary>
    internal static string? Refusal(
        RunResult run,
        RunPlan plan,
        string? machine,
        RunResult rerun,
        RunPlan rerunPlan,
        string? rerunMachine,
        bool sameEngine
    )
    {
        var otherCommit = rerun.Provenance.SourceCommit != run.Provenance.SourceCommit;
        if (rerun.Provenance.ProtocolSha256 != run.Provenance.ProtocolSha256 || rerunPlan.SuiteName != plan.SuiteName)
        {
            return "ran another protocol or suite; a rerun must run the published run's protocol under its suite.";
        }
        if (!Whole(plan, rerunPlan))
        {
            return otherCommit ? "ran another commit; a rerun of missed floors must run the published run's commit." : null;
        }
        var requested = rerun.Scope.RequestedProviders;
        if (requested.Count == 0 || !requested.All(plan.Providers.Contains))
        {
            return "ran a database the run did not; a rerun stands for the run's own databases.";
        }
        if (rerun.Status != "PASS")
        {
            return "did not pass; a rerun of the whole suite stands for a database only when it passed there.";
        }
        if (machine is null || machine != rerunMachine)
        {
            return "ran on another machine; a rerun's figures stand beside the run's only from the same one.";
        }
        if (run.Provenance.SourceDirty || rerun.Provenance.SourceDirty)
        {
            return "or the run was built with uncommitted changes; a rerun of the whole suite stands for a database only when both builds are their commits and nothing more.";
        }
        if (otherCommit && !sameEngine)
        {
            return $"ran commit {rerun.Provenance.SourceCommit}, which this repository does not hold or which changes more than Verify and the tests.";
        }
        return
            run.Cases.FirstOrDefault(c => requested.Contains(c.Provider) && c.Status == "FAIL" && c.Measurement != "MISSED") is { } failed
            ? $"stands for {failed.Provider}, where the run failed {failed.Id}; a rerun stands for a database's unfinished cases and missed floors, never for a failure."
            : null;
    }

    /// <summary>Whether a run and its rerun each ran their suite's scenarios, every one and no other.</summary>
    private static bool Whole(RunPlan plan, RunPlan rerunPlan) =>
        new[] { plan, rerunPlan }.All(p => p.Scenarios.Select(s => s.Id).ToHashSet(StringComparer.Ordinal).SetEquals(p.Suite.Scenarios));

    /// <summary>Whether two commits this repository holds have trees that differ only in Verify and the tests.</summary>
    private static async Task<bool> SameEngineAsync(string run, string rerun, CancellationToken ct)
    {
        foreach (var commit in new[] { run, rerun })
        {
            if (
                commit.Length != 40
                || !commit.All(Uri.IsHexDigit)
                || await SuiteRunner.GitAsync(["rev-parse", "--verify", "--quiet", $"{commit}^{{commit}}"], ct) != commit
            )
            {
                return false;
            }
        }
        // A user's diff.relative would list only the paths under the working directory.
        return await SuiteRunner.GitAsync(["-c", "diff.relative=false", "diff", "--no-renames", "--name-only", run, rerun], ct)
                is { } changed
            && changed
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .All(path =>
                    path.StartsWith("tools/Acta.Verify/", StringComparison.Ordinal) || path.StartsWith("tests/", StringComparison.Ordinal)
                );
    }

    private static RunPlan PlanOf(string directory) =>
        JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(directory, "resolved-plan.json")), VerifyJson.Default.RunPlan)
        ?? throw new InvalidDataException($"The bundle {directory} has no readable plan.");

    /// <summary>The CPU a bundle's run recorded, which its report's claims name.</summary>
    private static string? MachineOf(string directory) =>
        JsonSerializer
            .Deserialize(File.ReadAllText(Path.Combine(directory, "environment.json")), VerifyJson.Default.DictionaryStringString)
            ?.GetValueOrDefault("cpu_model");
}
