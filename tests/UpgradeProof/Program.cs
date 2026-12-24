using System.Globalization;
using System.Text.RegularExpressions;
using Acta;
using Acta.Sqlite;
using UpgradeProof;

[assembly: JobNamespace("upgrade")]

// One leg of the proof. run.ps1 says which build runs which leg, in what order, and which processes it kills between them.
//   Program <leg> <provider> <folder> <settings> [round]
var leg = args[0];
var folder = args[2];
var database = new Database(Enum.Parse<DbProvider>(args[1], ignoreCase: true), folder, args[3]);
var round = args.ElementAtOrDefault(4);
Effects.Folder = folder;

const int Executors = 4;
var version = Effects.EngineVersion;
var failed = false;
Console.WriteLine($"{leg} {round}".TrimEnd() + $": Acta {version}, {database.Driver}");

// A leg that hangs, or a worker whose script is gone, ends by itself.
var lifetime = TimeSpan.FromMinutes(10);
await using var watchdog = new Timer(
    _ =>
    {
        Console.Error.WriteLine($"{leg}: still running after {lifetime}");
        Environment.Exit(3);
    },
    null,
    lifetime,
    Timeout.InfiniteTimeSpan
);

switch (leg)
{
    case "create":
        await database.RecreateAsync();
        Effects.Mark("previous-migrations", string.Join(' ', (await MigrateAsync()).Applied));
        break;

    case "start":
        await StartAsync();
        break;

    case "finish":
        await FinishAsync();
        break;

    case "after":
        await AfterAsync();
        break;

    case "worker":
        await MigrateAsync();
        await using (var worker = await ActaHost.StartAsync(Configure))
        {
            while (!Effects.Marked("stop-workers"))
            {
                await Task.Delay(50);
            }
            // Throws when the worker's runtime has faulted.
            await worker.StopAsync();
        }
        break;

    case "stream":
        await StreamAsync();
        break;

    case "migrate":
        await MigrateUnderLoadAsync();
        break;

    case "meet":
        await MeetAsync();
        break;

    case "take-over":
        await TakeOverAsync();
        break;

    default:
        throw new ArgumentException($"Unknown leg '{leg}'.");
}

return failed ? 1 : 0;

// Leaves work in flight: attempts inside a step's body, signal waits, a child wait, a sleep and blocked lane members.
async Task StartAsync()
{
    await using var acta = await ActaHost.StartAsync(Configure);
    var jobs = acta.Jobs;
    await jobs.EnqueueAsync(UpgradeJobs.ChargeOrder(), o => o.IdempotencyKey("charge"));
    await jobs.EnqueueAsync(UpgradeJobs.QuoteOrder(), o => o.IdempotencyKey("quote"));
    await jobs.EnqueueAsync(UpgradeJobs.PaySupplier(), o => o.IdempotencyKey("payout"));
    await jobs.EnqueueAsync(UpgradeJobs.FulfilOrder(), o => o.IdempotencyKey("fulfil"));
    await jobs.EnqueueAsync(UpgradeJobs.ImportPrices(), o => o.IdempotencyKey("import"));
    for (var number = 1; number <= 3; number++)
    {
        await jobs.EnqueueAsync(UpgradeJobs.PostEntry(new LedgerEntry(number)), o => o.IdempotencyKey($"entry-{number}"));
    }
    await Until.HoldsAsync("the work in flight", async () =>
        Effects.Read("charge-card").Length == 1
        && Effects.Read("send-wire").Length == 1
        && Effects.Read("pack").Length == 1
        && Effects.Read("post").Length == 1
        && await StatusAsync(jobs, "quote") == JobStatus.Suspended
        && await StatusAsync(jobs, "fulfil") == JobStatus.Suspended
        && await StatusAsync(jobs, "import") == JobStatus.Suspended
        && await StatusAsync(jobs, "entry-2") == JobStatus.Blocked
        && await StatusAsync(jobs, "entry-3") == JobStatus.Blocked
    );

    // Last, so that its sleep outlasts this process.
    await jobs.EnqueueAsync(UpgradeJobs.RemindCustomer(), o => o.IdempotencyKey("remind"));
    ExplainJobWait? sleep = null;
    await Until.HoldsAsync("the sleep", async () =>
        (sleep = (await jobs.ExplainAsync(Job("remind")))?.ActiveWait) is { Kind: CheckpointKind.Timer, DueAtUtc: not null }
    );
    Effects.Mark("sleep-due", sleep!.DueAtUtc!.Value.ToString("O"));

    Console.WriteLine(
        "  left in flight: four attempts inside a step's body, two signal waits, a child wait, a sleep, two blocked lane members"
    );
    // The process ends inside the bodies, as a killed worker does: nothing settles the attempts or frees their leases.
    Environment.Exit(0);
}

async Task FinishAsync()
{
    await UpgradeAsync();
    Effects.OpenGate();
    await using var acta = await ActaHost.StartAsync(Configure);
    var jobs = acta.Jobs;
    await jobs.RaiseSignalAsync(Job("quote"), "approval");
    await jobs.RaiseSignalAsync(Job("import"), "go");

    var charged = await jobs.WaitAsync(Job("charge"), Until.Limit);
    var keys = Effects.Read("charge-card");
    Check(
        $"an ordinary step that lost its attempt runs again under the same key: {Listed(keys.Select(run => run.Value))}",
        charged.Succeeded && keys.Length == 2 && keys[0].Value == keys[1].Value
    );

    var quoted = await jobs.WaitAsync<Quote>(Job("quote"), Until.Limit);
    var prices = Effects.Read("price-order");
    Check(
        $"a finished step's typed result is read back after the wait; runs of its body: {prices.Length}",
        quoted.TryGetValue(out var quote) && prices.Length == 1 && quote == new Quote(Guid.Parse(prices[0].Value), 129.90m)
    );

    var paid = await jobs.WaitAsync(Job("payout"), Until.Limit);
    var wire = (await jobs.ListStepsAsync(new ListJobStepsQuery(Job("payout")))).Items.Single();
    var wires = Effects.Read("send-wire");
    Check(
        $"a started at-most-once step is not run again: step {wire.Status}, job {paid.Status}; runs of its body: {wires.Length}",
        wire.Status == StepStatus.Interrupted && paid.Status == JobStatus.Failed && wires.Length == 1
    );

    var fulfilled = await jobs.WaitAsync<Parcel>(Job("fulfil"), Until.Limit);
    var packed = Effects.Read("pack");
    var reserved = Effects.Read("reserve-stock").Length;
    Check(
        $"a parent takes the result of a child it called before the upgrade; runs of its first step: {reserved}, of the child: {packed.Length}",
        fulfilled.TryGetValue(out var parcel) && reserved == 1 && packed.Length == 2 && parcel.Id == Guid.Parse(packed[1].Value)
    );

    var imported = await jobs.WaitAsync<int>(Job("import"), Until.Limit);
    var cursors = Effects.Read("first-cursor");
    Check(
        $"a variable set before a wait is read after it; set {Listed(cursors.Select(run => run.Value))}, read {imported.Value}",
        imported.Succeeded && cursors.Length == 1 && $"{imported.Value}" == cursors[0].Value
    );

    var posted = true;
    for (var number = 1; number <= 3; number++)
    {
        posted &= (await jobs.WaitAsync(Job($"entry-{number}"), Until.Limit)).Succeeded;
    }
    var entries = Listed(Effects.Read("post").Select(run => run.Value));
    Check($"a lane whose first job lost its attempt keeps its order: {entries}", posted && entries == "1, 1, 2, 3");

    var reminded = await jobs.WaitAsync(Job("remind"), Until.Limit);
    var due = DateTime.Parse(Effects.ReadMark("sleep-due"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    var landed = (await jobs.GetAsync(Job("remind")))!.ModifiedAtUtc;
    var asked = Effects.Read("ask-review");
    Check(
        $"a sleep goes on here and not before it is due: due {due:HH:mm:ss.fff}, landed {landed:HH:mm:ss.fff}",
        reminded.Succeeded
            && landed >= due
            && Effects.Read("thank-customer").Length == 1
            && asked.Select(run => run.Version).SequenceEqual([version])
    );
}

async Task AfterAsync()
{
    var (applied, catalog) = await MigrateAsync();
    Check($"the previous release applies no migration to the newer database: {Listed(applied)}", applied.Count == 0);
    Check("the previous release's deploy leaves the newer catalog as it is", catalog.IsOlder);

    await using var acta = await ActaHost.StartAsync(Configure);
    var jobs = acta.Jobs;
    var again = await jobs.CallAsync(UpgradeJobs.ChargeOrder(), Until.Limit);
    Check($"the previous release runs one more job: {again.Status}", again.Succeeded);
}

// Short jobs, one after the other, from before the migration until after it, beside one attempt that holds across it.
async Task StreamAsync()
{
    await using var acta = await ActaHost.StartAsync(ConfigureClient);
    var jobs = acta.Jobs;
    await jobs.EnqueueAsync(UpgradeJobs.ChargeOrder(), o => o.IdempotencyKey("held"));
    var stream = new List<JobHandle>();
    await Until.HoldsAsync("the end of the stream", async () =>
    {
        stream.Add(await jobs.EnqueueAsync(UpgradeJobs.StampInvoice()));
        return Effects.Marked("end-stream");
    });

    var first = 0;
    foreach (var job in stream)
    {
        var outcome = await job.WaitAsync(Until.Limit);
        first += outcome.Succeeded && (await jobs.GetAsync(job))!.ExecutionNumber == 1 ? 1 : 0;
    }
    var stamps = Effects.Read("stamp");
    Check(
        $"every job of the stream succeeds in its first execution: {first} of {stream.Count}; runs: {stamps.Length}",
        first == stream.Count && stamps.Length == stream.Count
    );
    var gap = stamps.Zip(stamps.Skip(1), (a, b) => b.AtUtc - a.AtUtc).Max();
    Console.WriteLine($"  the longest gap between two jobs of the stream: {gap.TotalMilliseconds:0} ms");
}

async Task MigrateUnderLoadAsync()
{
    const int Enough = 20;
    await Until.HoldsAsync("the stream and the held job", () =>
        Task.FromResult(Effects.Read("stamp").Length >= Enough && Effects.Read("charge-card").Length == 1)
    );
    await UpgradeAsync();
    var before = Effects.Read("stamp").Length;
    await Until.HoldsAsync("the stream to go on", () => Task.FromResult(Effects.Read("stamp").Length >= before + Enough));
    Effects.Mark("end-stream");

    Effects.OpenGate();
    await using var acta = await ActaHost.StartAsync(ConfigureClient);
    var held = await acta.Jobs.WaitAsync(Job("held"), Until.Limit);
    var executions = (await acta.Jobs.GetAsync(Job("held")))!.ExecutionNumber;
    var runs = Effects.Read("charge-card");
    Check(
        $"an attempt that the migration ran under lands: {held.Status} in execution {executions}, on Acta {Listed(runs.Select(run => run.Version))}",
        held.Succeeded && executions == 1 && runs.Length == 1 && runs[0].Version != version
    );
}

// Twice as many jobs as one worker has executors, each held in its body, so the two workers hold half of them each.
async Task MeetAsync()
{
    Effects.CloseGate();
    await using var acta = await ActaHost.StartAsync(ConfigureClient);
    foreach (var key in RoundKeys())
    {
        await acta.Jobs.EnqueueAsync(UpgradeJobs.ChargeOrder(), o => o.IdempotencyKey(key));
    }
    BodyRun[] runs = [];
    await Until.HoldsAsync("every body of the round", async () =>
        (runs = [.. (await RoundRunsAsync(acta.Jobs)).SelectMany(job => job)]).Length >= 2 * Executors
    );
    var holders = runs.GroupBy(run => run.Version).ToDictionary(group => group.Key, group => group.Count());
    Check(
        $"both releases claim the jobs that Acta {version} enqueued: {Listed(holders.Select(holder => $"{holder.Value} on {holder.Key}"))}",
        holders.Count == 2 && holders.Values.All(count => count == Executors)
    );
}

async Task TakeOverAsync()
{
    Effects.OpenGate();
    await using var acta = await ActaHost.StartAsync(ConfigureClient);
    var succeeded = 0;
    foreach (var key in RoundKeys())
    {
        succeeded += (await acta.Jobs.WaitAsync(Job(key), Until.Limit)).Succeeded ? 1 : 0;
    }
    Check($"every job of the round succeeds: {succeeded}", succeeded == 2 * Executors);

    var jobs = (await RoundRunsAsync(acta.Jobs)).ToLookup(job => job[0].Version == version);
    Check(
        $"Acta {version} finishes the jobs the killed worker held, under the same keys: {jobs[false].Count()}",
        jobs[false].Count() == Executors
            && jobs[false].All(job => job.Length == 2 && job[1].Version == version && job[1].Value == job[0].Value)
    );
    Check(
        $"the jobs it held itself run once: {jobs[true].Count()}",
        jobs[true].Count() == Executors && jobs[true].All(job => job.Length == 1)
    );
}

async Task UpgradeAsync()
{
    // What this build ships is what it applies to an empty file: a migration has one name on every provider.
    var shipped = await SqliteMigrations.ApplyAsync($"Data Source={Path.Combine(folder, "empty.db")}");
    var pending = shipped.Except(Effects.ReadMark("previous-migrations").Split(' ')).ToArray();

    // A build that ships no migration the previous release lacks starts on that release's database as it is, so only a
    // pending migration has a refusal to show.
    if (pending.Length > 0)
    {
        var refusal = "";
        try
        {
            await using var early = await ActaHost.StartAsync(Configure);
        }
        catch (InvalidOperationException refused)
        {
            refusal = refused.Message;
        }
        var missing = Regex.Matches(refusal, @"\bM\d{14}_\w+").Select(match => match.Value).ToArray();
        Check(
            $"a start before the deploy is refused and names what is missing: {Listed(missing)}",
            refusal.Length > 0 && missing.SequenceEqual(pending)
        );
    }

    var (applied, catalog) = await MigrateAsync();
    Check($"the deploy applies what the previous release does not ship: {Listed(applied)}", applied.SequenceEqual(pending));
    Check(
        $"the deploy is taken and changes no stored definition; unchanged: {catalog.Unchanged}; added: {Listed(catalog.Added)}; changed: {Listed(catalog.Changed)}; no longer declared: {Listed(catalog.Undeclared)}",
        !catalog.IsOlder && catalog.Unchanged > 0 && catalog.Added.Count == 0 && catalog.Changed.Count == 0 && catalog.Undeclared.Count == 0
    );
}

async Task<(IReadOnlyList<string> Applied, ActaNamespaceDeployment Catalog)> MigrateAsync()
{
    var deployment = await ActaHost.MigrateAsync(Configure);
    Console.WriteLine($"  migrations applied: {Listed(deployment.AppliedMigrations)}");
    return (deployment.AppliedMigrations, deployment.Namespaces.Single());
}

IEnumerable<string> RoundKeys() => Enumerable.Range(1, 2 * Executors).Select(number => $"{round}-{number}");

// The runs of each job of the round that has started, oldest first.
async Task<IReadOnlyList<BodyRun[]>> RoundRunsAsync(IJobs jobs)
{
    var runs = new List<BodyRun[]>();
    foreach (var key in RoundKeys())
    {
        runs.Add(Effects.Read("charge-card", (await jobs.GetAsync(Job(key)))!.JobRef));
    }
    return [.. runs.Where(job => job.Length > 0)];
}

static JobLookup Job(string key) => JobLookup.ByIdempotencyKey("upgrade", key);

static async Task<JobStatus?> StatusAsync(IJobs jobs, string key) => (await jobs.GetStatusAsync(Job(key)))?.Status;

void ConfigureClient(IActaBuilder j)
{
    database.Use(j);
    j.ConfigureOptions(o => o.DeploymentVersion = version);
}

void Configure(IActaBuilder j)
{
    ConfigureClient(j);
    j.ConfigureOptions(o =>
    {
        // A lease lasts four heartbeats, so recovery takes a lost attempt over within seconds.
        o.Advanced.HeartbeatInterval = TimeSpan.FromSeconds(1);
        // Another process enqueues, and no wakeup crosses a process.
        o.Advanced.SafetyPollInterval = TimeSpan.FromMilliseconds(100);
        if (leg == "worker")
        {
            o.MaxConcurrentExecutors = Executors;
        }
    });
    j.AddWorker<UpgradeJobs>();
}

void Check(string claim, bool holds)
{
    Console.WriteLine($"  {(holds ? "ok    " : "FAILED")} {claim}");
    failed |= !holds;
}

static string Listed(IEnumerable<string> items) => string.Join(", ", items.DefaultIfEmpty("none"));
