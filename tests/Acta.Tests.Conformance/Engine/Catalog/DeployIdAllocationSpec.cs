using System.Globalization;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Engine.Scheduling;
using Acta.Tests.Conformance.Testing;
using Xunit;
using Run = (int ExitCode, string[] Lines, string Error);

namespace Acta.Tests.Conformance.Engine.Catalog;

/// <summary>The first release before it had a schedule: its one job that the next release changes.</summary>
public sealed class DeployUnscheduledManifest : IJobManifest
{
    public static JobDescriptorManifest Descriptors { get; } =
        new("default", [.. DeployFirstManifest.Descriptors.Descriptors.Where(d => d.JobName == DeployFirstManifest.ChangedJob)]);
}

/// <summary>The first release's jobs, each with one more attempt.</summary>
public sealed class DeployOneMoreAttemptManifest : IJobManifest
{
    public static JobDescriptorManifest Descriptors { get; } =
        new("default", [.. DeployFirstManifest.Descriptors.Descriptors.Select(d => d with { MaxAttempts = d.MaxAttempts + 1 })]);
}

/// <summary>The first release's jobs, each with two more attempts.</summary>
public sealed class DeployTwoMoreAttemptsManifest : IJobManifest
{
    public static JobDescriptorManifest Descriptors { get; } =
        new("default", [.. DeployFirstManifest.Descriptors.Descriptors.Select(d => d with { MaxAttempts = d.MaxAttempts + 2 })]);
}

/// <summary>
/// A deploy runs at every release, and in development at every start, over jobs that are mostly there already. An upsert
/// draws an id for each row it offers before it finds the row, so the 32-bit ids of definitions and schedules would
/// drain at deploy rate. The statements update what exists and insert what is missing, and two deploys of one namespace
/// at once still leave one whole catalog.
/// </summary>
[ConformanceSpec(
    "catalog.deploy.id-allocation",
    "A deploy draws an id only for a row it adds",
    Area = "Catalog",
    Contract = "A deploy draws a definition or schedule id only for a row it inserts, and two deploys of one namespace at once leave one row for each definition and schedule."
)]
public sealed class DeployIdAllocationSpec : DeployDurableNamesBase
{
    private const string Third = "1.2.0+0ddba11";

    private static readonly string[] FirstJobs = [.. DeployFirstManifest.Descriptors.Descriptors.Select(d => d.JobName)];

    /// <summary>
    /// The id sources are read whole, so no other class may draw from them, and SQLite keeps a schema of its own only
    /// here.
    /// </summary>
    protected override bool OwnLedger => true;

    [Fact(DisplayName = "A deploy of jobs that are already deployed draws no id, as the same build and as the next version")]
    public async Task A_deploy_of_what_is_deployed_draws_no_id()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("ids-again");
        await DeployAsync<DeployFirstManifest>(ns, First, ct);
        var drawn = await IdsDrawnAsync(ct);
        var jobIds = await JobIdsDrawnAsync(ct);
        var catalog = await ReadCatalogAsync(ns, ct);

        await DeployAsync<DeployFirstManifest>(ns, First, ct);
        await DeployAsync<DeployFirstManifest>(ns, Second, ct);

        Assert.Equal(catalog, await ReadCatalogAsync(ns, ct));
        Assert.Equal(drawn, await IdsDrawnAsync(ct));
        Assert.Equal(jobIds, await JobIdsDrawnAsync(ct));
    }

    [Fact(DisplayName = "A deploy that changes one job and adds another draws ids for the added job alone")]
    public async Task A_deploy_draws_ids_for_the_job_it_adds_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("ids-next");
        await DeployAsync<DeployFirstManifest>(ns, First, ct);
        var drawn = await IdsDrawnAsync(ct);

        await DeployAsync<DeploySecondManifest>(ns, Second, ct);

        var added = $"definition {DeploySecondManifest.AddedJob} ";
        Assert.Contains(await ReadCatalogAsync(ns, ct), row => row.StartsWith(added, StringComparison.Ordinal));
        Assert.Equal(drawn?.Plus(definitions: 1, schedules: 0), await IdsDrawnAsync(ct));
    }

    [Fact(DisplayName = "The same new jobs deployed from two hosts at once land once, and the second deploy draws no id")]
    public async Task The_same_new_jobs_from_two_hosts_land_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("ids-twice");
        await DeployAsync<DeployUnscheduledManifest>(ns, First, ct);
        var drawn = await IdsDrawnAsync(ct);

        var runs = await TogetherAsync(
            ns,
            () => RunDeployAsync<DeployFirstManifest>(ns, Second, ct),
            () => RunDeployAsync<DeployFirstManifest>(ns, Second, ct),
            ct
        );

        Assert.All(runs, run => Assert.True(run.ExitCode == 0, run.Error));
        AssertFirstReleaseOnce(await ReadCatalogAsync(ns, ct));
        // The two jobs the first release has more, and the one schedule.
        Assert.Equal(drawn?.Plus(definitions: 2, schedules: 1), await IdsDrawnAsync(ct));
    }

    [Fact(DisplayName = "Jobs that are already deployed, deployed again from two hosts at once, are left as they were")]
    public async Task Deployed_jobs_from_two_hosts_are_left_as_they_were()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("ids-same");
        await DeployAsync<DeployFirstManifest>(ns, First, ct);
        var drawn = await IdsDrawnAsync(ct);
        var catalog = await ReadCatalogAsync(ns, ct);

        var runs = await TogetherAsync(
            ns,
            () => RunDeployAsync<DeployFirstManifest>(ns, First, ct),
            () => RunDeployAsync<DeployFirstManifest>(ns, First, ct),
            ct
        );

        Assert.All(runs, run => Assert.True(run.ExitCode == 0, run.Error));
        Assert.Equal(catalog, await ReadCatalogAsync(ns, ct));
        Assert.Equal(drawn, await IdsDrawnAsync(ct));
    }

    [Fact(DisplayName = "Two versions that change the same jobs, deployed at once, leave the jobs of one of them and never a mix")]
    public async Task Two_versions_of_the_same_jobs_leave_one_of_them_whole()
    {
        var ct = TestContext.Current.CancellationToken;
        var ns = Unique("ids-mix");
        await DeployAsync<DeployFirstManifest>(ns, First, ct);
        var drawn = await IdsDrawnAsync(ct);
        var before = await ReadAttemptsAsync(ns, ct);

        var runs = await TogetherAsync(
            ns,
            () => RunDeployAsync<DeployOneMoreAttemptManifest>(ns, Second, ct),
            () => RunDeployAsync<DeployTwoMoreAttemptsManifest>(ns, Third, ct),
            ct
        );

        Assert.All(runs, run => Assert.True(run.ExitCode == 0, run.Error));
        // Whichever committed last deployed whole over the other, and the namespace's version says which.
        var more = (await ReadNamespaceAsync(ns, ct))!.DeploymentVersion == Second ? 1 : 2;
        var after = await ReadAttemptsAsync(ns, ct);
        Assert.All(FirstJobs, job => Assert.Equal(before[job] + more, after[job]));
        Assert.Equal(drawn, await IdsDrawnAsync(ct));
    }

    [Fact(DisplayName = "A deploy that waits while another adds the same jobs and rolls back adds them itself")]
    public async Task A_deploy_that_waited_on_one_that_rolled_back_adds_the_jobs_itself()
    {
        var ct = TestContext.Current.CancellationToken;
        var one = Unique("ids-a");
        var other = Unique("ids-b");
        var failing = Unique("ids-c");
        await DeployAsync<DeployUnscheduledManifest>(one, First, ct);
        await DeployAsync<DeployUnscheduledManifest>(other, First, ct);
        // A deploy locks its namespaces in id order, so the first holds the one of the lower id while it waits for the other.
        var oneIsLower = await ChaosSpecHelpers.NamespaceIdAsync(Db, one, ct) < await ChaosSpecHelpers.NamespaceIdAsync(Db, other, ct);
        var (ns, held) = oneIsLower ? (one, other) : (other, one);
        var drawn = await IdsDrawnAsync(ct);

        // The first deploy locks the contested namespace and waits for the held one. Let go, it adds the jobs and then
        // fails on the last namespace's schedules, which name calendars nobody published.
        var runs = await TogetherAsync(
            held,
            () =>
                RunAsync(
                    j =>
                    {
                        j.OverrideNamespace<DeployFirstManifest>(ns).AddWorker<DeployFirstManifest>();
                        j.OverrideNamespace<DeployUnscheduledManifest>(held).AddWorker<DeployUnscheduledManifest>();
                        j.OverrideNamespace<CalendarScheduleManifest>(failing).AddWorker<CalendarScheduleManifest>();
                    },
                    Second,
                    ContractDriftMode.Warn,
                    ct,
                    "deploy"
                ),
            () => RunDeployAsync<DeployFirstManifest>(ns, Second, ct),
            ct
        );

        Assert.Equal(1, runs[0].ExitCode);
        Assert.Contains(CalendarScheduleManifest.CalendarName, runs[0].Error, StringComparison.Ordinal);
        Assert.True(runs[1].ExitCode == 0, runs[1].Error);
        Assert.Null(await ReadNamespaceAsync(failing, ct));
        AssertFirstReleaseOnce(await ReadCatalogAsync(ns, ct));
        // The first deploy added the schedule before it rolled back: a server keeps the id it drew, SQLite gives it back.
        var kept = Db.Provider == DbProvider.Sqlite ? 0 : 1;
        Assert.Equal(drawn?.Schedules + 1 + kept, (await IdsDrawnAsync(ct))?.Schedules);
    }

    private Task<Run> RunDeployAsync<TManifest>(string ns, string version, CancellationToken ct)
        where TManifest : class, IJobManifest => RunAsync<TManifest>(ns, version, ContractDriftMode.Warn, ct, "deploy");

    private async Task DeployAsync<TManifest>(string ns, string version, CancellationToken ct)
        where TManifest : class, IJobManifest
    {
        var run = await RunDeployAsync<TManifest>(ns, version, ct);
        Assert.True(run.ExitCode == 0, run.Error);
    }

    /// <summary>
    /// Runs two deploys so that both are in flight together: the test holds the schedule lock of
    /// <paramref name="gate"/> until the first waits for it and the second waits too, on that lock or on one the first
    /// holds. SQLite has one writer and no such lock, so there the two run in turn.
    /// </summary>
    private async Task<Run[]> TogetherAsync(string gate, Func<Task<Run>> first, Func<Task<Run>> second, CancellationToken ct)
    {
        if (Db.Provider == DbProvider.Sqlite)
        {
            return [await first(), await second()];
        }

        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var holder = await connection.BeginTransactionAsync(ct);
        var gateId = await ChaosSpecHelpers.NamespaceIdAsync(Db, gate, ct);
        await ScheduleLockGate.HoldAsync(Db, connection, holder, gateId, exclusive: true, ct);

        // The waits are told from other classes' by the schema's name, which only this class's statements carry.
        var a = Task.Run(first, ct);
        await LockWaitProbe.WaitAsync(Db, Schema.SchemaName, LockWait.ApplicationLock, a, holder, ct);
        var b = Task.Run(second, ct);
        await LockWaitProbe.WaitAsync(Db, Schema.SchemaName, LockWait.ApplicationLock, sessions: 2, Task.WhenAny(a, b).Unwrap(), ct);
        await holder.RollbackAsync(ct);
        return await Task.WhenAll(a, b).WaitAsync(SpecWaits.Gate, ct);
    }

    /// <summary>
    /// Asserts the first release's jobs stand once each, and the scheduled job's schedule once, on that job's own slot.
    /// </summary>
    private static void AssertFirstReleaseOnce(string[] catalog)
    {
        Assert.All(FirstJobs, job => Assert.Single(catalog, row => row.StartsWith($"definition {job} ", StringComparison.Ordinal)));
        var schedule = Assert.Single(catalog, row => row.StartsWith("schedule ", StringComparison.Ordinal));
        Assert.StartsWith($"schedule {DeployFirstManifest.ScheduledJob}/", schedule, StringComparison.Ordinal);
        Assert.EndsWith($" of {DeployFirstManifest.ScheduledJob}", schedule, StringComparison.Ordinal);
    }

    private async Task<NamespaceEntity?> ReadNamespaceAsync(string ns, CancellationToken ct) =>
        await Db.From<NamespaceEntity>().Where(n => n.NamespaceName == ns).SingleOrDefaultAsync(ct);

    /// <summary>
    /// The namespace's definitions and schedules, a row each with its id and version, in a stable order. A schedule names
    /// its definition, so one that hangs on another namespace's definition fails the read, and the job its slot is for.
    /// </summary>
    private async Task<string[]> ReadCatalogAsync(string ns, CancellationToken ct)
    {
        var namespaceId = await ChaosSpecHelpers.NamespaceIdAsync(Db, ns, ct);
        var definitions = await Db.From<DefinitionEntity>().Where(d => d.NamespaceId == namespaceId).ToListAsync(ct);
        var schedules = await Db.From<ScheduleEntity>().Where(s => s.NamespaceId == namespaceId).ToListAsync(ct);
        var slots = await Db.From<JobEntity>().Where(j => j.NamespaceId == namespaceId && j.Kind == JobKind.Permanent).ToListAsync(ct);
        var names = definitions.ToDictionary(d => d.Id, d => d.DefinitionName);
        var slotJobs = slots.ToDictionary(j => j.Id, j => names[j.DefinitionId]);
        return
        [
            .. definitions.Select(d => $"definition {d.DefinitionName} #{d.Id} v{d.Version}").Order(StringComparer.Ordinal),
            .. schedules
                .Select(s =>
                    $"schedule {names[s.DefinitionId]}/{s.ScheduleName} #{s.Id} v{s.Version} on slot #{s.JobId} of {slotJobs.GetValueOrDefault(s.JobId ?? 0, "no job")}"
                )
                .Order(StringComparer.Ordinal),
        ];
    }

    private async Task<Dictionary<string, int>> ReadAttemptsAsync(string ns, CancellationToken ct)
    {
        var namespaceId = await ChaosSpecHelpers.NamespaceIdAsync(Db, ns, ct);
        var definitions = await Db.From<DefinitionEntity>().Where(d => d.NamespaceId == namespaceId).ToListAsync(ct);
        return definitions.ToDictionary(d => d.DefinitionName, d => d.MaxAttempts);
    }

    /// <summary>
    /// The ids the schema's definitions and schedules have drawn so far, read from the id source of PostgreSQL and of
    /// SQLite. Null elsewhere: SQL Server reports an identity that drew nothing as its seed, the same as after its first
    /// row, YugabyteDB hands a session a block of ids, and CockroachDB's source is not read here.
    /// </summary>
    private async Task<Ids?> IdsDrawnAsync(CancellationToken ct) =>
        Db.Provider == DbProvider.Sqlite || (Db.Provider == DbProvider.Postgres && IntegrationConfig.PostgresServer == PgServer.PostgreSql)
            ? new Ids(await IdsDrawnAsync("definitions", "definition_id", ct), await IdsDrawnAsync("schedules", "schedule_id", ct))
            : null;

    /// <summary>
    /// The job ids drawn so far, of which a deploy takes one for a permanent job it adds. Null off SQLite: PostgreSQL
    /// hands a session several job ids at once.
    /// </summary>
    private async Task<long?> JobIdsDrawnAsync(CancellationToken ct) =>
        Db.Provider == DbProvider.Sqlite ? await IdsDrawnAsync("jobs", "job_id", ct) : null;

    private async Task<long> IdsDrawnAsync(string table, string column, CancellationToken ct)
    {
        await using var connection = await Db.OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        if (Db.Provider == DbProvider.Sqlite)
        {
            cmd.CommandText = $"SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = '{Schema.SchemaName}_{table}'), 0)";
        }
        else
        {
            var sequence = $"pg_get_serial_sequence('{Schema.SchemaName}.{table}', '{column}')::regclass";
            // A sequence that hands a session several values at once moves by more than was drawn, or not at all.
            cmd.CommandText = $"SELECT seqcache FROM pg_sequence WHERE seqrelid = {sequence}";
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
            cmd.CommandText = $"SELECT COALESCE(pg_sequence_last_value({sequence}), 0)";
        }

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private readonly record struct Ids(long Definitions, long Schedules)
    {
        public Ids Plus(long definitions, long schedules) => new(Definitions + definitions, Schedules + schedules);
    }
}
