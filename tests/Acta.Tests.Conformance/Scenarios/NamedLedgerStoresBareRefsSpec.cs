using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Scenarios;

/// <summary>
/// On a named ledger every ref the engine hands out is an address, and every ref it stores is bare, so a database keeps
/// the same rows whatever name its ledger answers to. Every other spec runs on an unnamed ledger, where an address and a
/// bare ref print alike, so only this one sees an address that leaks into a row: it scans every column of every table,
/// bytes decoded, after each act, since a parked command, a pending latch and a deadline are gone by the end. A table
/// added later is scanned without a change here.
/// </summary>
[ConformanceSpec(
    "ledger.named-ledger-stores-bare-refs",
    "A named ledger hands out addresses and stores bare refs",
    Area = "Reads",
    Contract = "On a named ledger every ref the engine hands out carries the ledger's name, and no column of any table stores a ref with an address or the name as one."
)]
[Deploys(
    "echo",
    "job-child-echo",
    "job-child-fail",
    "job-parent-of-tree",
    "named-ledger-failed-call",
    "named-ledger-probe",
    "named-ledger-ref-child",
    "named-ledger-scheduled",
    "named-ledger-writes"
)]
public sealed partial class NamedLedgerStoresBareRefsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<NamedLedgerStoresBareRefsSpec>>
{
    // No word or key the run stores holds these letters.
    private const string LedgerName = "zqv7";

    private readonly RefCapture _logged = new();

    protected override bool OwnLedger => true;

    private string SourceTable => "acta_outbox_nl_" + TestId;

    private int NamespaceId => Runtime.RegisteredNamespaceIds[TestNamespace];

    protected override void ConfigureServices(IServiceCollection services, string testNamespace)
    {
        services.AddActa(j =>
        {
            Fixture.ApplyProvider(j, Schema.SchemaName);
            j.OverrideNamespace<JobsOf<NamedLedgerStoresBareRefsSpec>>(testNamespace);
            j.OverrideNamespace<TestJobsManifest>(testNamespace);
            j.AddWorker<JobsOf<NamedLedgerStoresBareRefsSpec>>(w =>
            {
                w.OwnerTeam = "test";
                w.Description = GetType().FullName;
                w.AddOutboxRelay("named-src", source =>
                {
                    source.Table = SourceTable;
                    Fixture.ApplyOutboxSource(source);
                });
            });
        });
        services.Configure<JobsOptions>(o => o.Advanced.RunSystemJobs = false);
        services.Configure<SqlProviderOptions>(o => o.LedgerName = LedgerName);
        services.AddSingleton<ILoggerFactory>(_logged);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
    }

    protected override async ValueTask AfterInitializeAsync()
    {
        await Fixture.ApplyOutboxDdlAsync(SourceTable);
        await base.AfterInitializeAsync();
    }

    [Fact(
        DisplayName = "A tree, its failures' alerts, a handler's alert, reset and child, an outbox relay, an acknowledge and a trigger hand out addresses and store no address anywhere"
    )]
    public async Task Every_act_hands_out_addresses_and_stores_bare_refs()
    {
        var ct = TestContext.Current.CancellationToken;
        var strays = new List<string>();

        // A tree of called, mapped and grouped children whose grouped failure fails the root, and an unnamed child.
        var tree = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "job-parent-of-tree", JobPayload.None), ct);
        var unnamed = await Jobs.EnqueueAsync(
            new EnqueueJobRequest(TestNamespace, "job-child-echo", JobPayload.Json(new ChildEcho(3)), ParentJobId: tree.JobId),
            ct
        );
        await TickUntilAsync(
            async () =>
            {
                strays.AddRange(await StraysAsync("a tick of the tree", ct));
                return await FinishedAsync(tree.JobId, ct) && await FinishedAsync(unnamed.JobId, ct);
            },
            ct
        );

        // A root that fails because the child it called failed, and the incidents every failure opens, delivered.
        var failed = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "named-ledger-failed-call", JobPayload.None), ct);
        await TickUntilAsync(
            async () =>
            {
                strays.AddRange(await StraysAsync("a tick of the failed call", ct));
                return await FinishedAsync(failed.JobId, ct);
            },
            ct
        );
        await AlertTestOps.RunAlertsJobAsync(Services, TestNamespace, NamespaceId, failed.JobId, options: null, drain: null, ct);
        strays.AddRange(await StraysAsync("the alerts pass", ct));

        // A handler that raises an alert, resolves it by its key, starts a child, and resets its state.
        var probe = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "named-ledger-probe", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(probe, ct));
        strays.AddRange(await StraysAsync("the probe", ct));

        // A handler's ordinary writes, which stay, each holding its own addressed ref typed: a step's result, a variable,
        // progress, a note's detail, a child's input and the job's result.
        var writes = await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "named-ledger-writes", JobPayload.None), ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(writes, ct));
        strays.AddRange(await StraysAsync("the writes", ct));

        // A relay with one malformed row, which a requeue and then a discard by its address reach.
        var relayed = OutboxRow(Unique("relayed"), meta: null);
        var malformed = OutboxRow(Unique("malformed"), meta: """{"tags":[{"value":"no-name"}]}""");
        await Fixture.SeedOutboxRowAsync(SourceTable, relayed);
        await Fixture.SeedOutboxRowAsync(SourceTable, malformed);
        await RunRelayPassAsync(ct);
        var address = new JobRef(malformed.JobRef, LedgerName);
        Assert.Equal(ControlAction.Accepted, (await Jobs.As("op-1").Outbox.RequeueAsync(TestNamespace, [address], "fixed", ct)).Action);
        strays.AddRange(await StraysAsync("the parked requeue", ct));
        await RunRelayPassAsync(ct);
        strays.AddRange(await StraysAsync("the requeue", ct));
        strays.AddRange(SourceStrays(await Fixture.ReadOutboxRowAsync(SourceTable, malformed.JobRef)));
        Assert.Equal(ControlAction.Accepted, (await Jobs.Outbox.DiscardAsync(TestNamespace, [address], ct: ct)).Action);
        strays.AddRange(await StraysAsync("the parked discard", ct));
        await RunRelayPassAsync(ct);
        Assert.False((await Fixture.ReadOutboxRowAsync(SourceTable, malformed.JobRef)).Exists);

        // An acknowledge by address, and a trigger whose root's ref is minted for it.
        var incident = (await Jobs.Alerts.ListAsync(new ListAlertsQuery(Job: failed.JobRef), ct)).Items[0];
        var acknowledged = await Jobs.As("op-1").Alerts.AcknowledgeAsync(incident.AlertRef, "seen", ct);
        Assert.Equal(ControlAction.Applied, acknowledged.Action);
        var triggered = await Jobs.Schedules.TriggerAsync(new ScheduleLookup(TestNamespace, "named-ledger-scheduled", "daily"), ct: ct);
        Assert.Equal(ControlAction.Applied, triggered.Action);
        var root = await Jobs.GetIdAsync(triggered.JobRef!.Value, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(root!.JobId, ct));
        strays.AddRange(await StraysAsync("the end", ct));

        // Stamping is on: what the engine handed the handler and the caller, what it logged, and what it reads back.
        var handed = NamedLedgerProbes.Handed[probe.JobId];
        var worker = Assert.Single((await Jobs.Workers.ListAsync(new ListWorkersQuery(JobNamespace: TestNamespace), ct)).Items);
        var events = new List<ListEventsItem>();
        for (string? cursor = null; ; )
        {
            var page = await Jobs.Ledger.ListEventsAsync(new ListEventsQuery(JobNamespace: TestNamespace, Cursor: cursor), ct);
            events.AddRange(page.Items);
            if (!page.HasMore)
            {
                break;
            }
            cursor = page.NextCursor;
        }
        var refs = new List<(string Where, string? Ref)>
        {
            ("the enqueue", tree.JobRef.ToString()),
            ("ctx.JobRef", handed.Own.ToString()),
            ("a child's handle", handed.Child.ToString()),
            ("ctx.AlertAsync", handed.Alert.ToString()),
            ("the acknowledge", acknowledged.AlertRef.ToString()),
            ("the trigger", triggered.JobRef.ToString()),
            ("the job", (await Jobs.GetAsync(probe, ct))!.JobRef.ToString()),
            ("the alert", (await Jobs.Alerts.GetAsync(handed.Alert.Bare, ct))!.AlertRef.ToString()),
            ("the alert's job", incident.JobRef.ToString()),
            ("the worker", worker.WorkerRef.ToString()),
            ("the worker read", (await Jobs.Workers.GetAsync(worker.WorkerRef.Bare, ct))!.WorkerRef.ToString()),
            ("the handle", (await Jobs.GetHandleAsync(probe.JobRef.Bare, ct))!.JobRef.ToString()),
        };
        var listed = (await Jobs.ListAsync(new ListJobsQuery(JobNamespace: TestNamespace), ct)).Items;
        refs.AddRange(
            listed.SelectMany(j => new[] { j.JobRef, j.ParentJobRef, j.LineageRootJobRef }).Select(r => ("the list", r?.ToString()))
        );
        refs.AddRange(
            events
                .Where(e => e.Entity is EntityKind.Job or EntityKind.Worker or EntityKind.Alert)
                .Select(e => ($"{e.EventCode}'s subject", e.Subject))
        );
        refs.AddRange(events.SelectMany(e => new[] { e.JobRef, e.LineageRootJobRef }).Select(r => ("an event", r?.ToString())));
        refs.AddRange(events.Select(e => ("an event's worker", e.WorkerRef?.ToString())));
        refs.AddRange(_logged.Refs.Select(field => ($"the log's {field.Name}", (string?)field.Value)));
        Assert.Contains(_logged.Refs, field => field.Name == "ActaJobRef" && field.Value == probe.JobRef.ToString());
        Assert.Contains(_logged.Refs, field => field.Name == "ActaAlertRef");
        Assert.Contains(events, e => e.Entity == EntityKind.Job && e.Subject is not null);
        Assert.Contains(events, e => e.Entity == EntityKind.Worker && e.Subject is not null);
        Assert.Contains(events, e => e.Entity == EntityKind.Alert && e.Subject is not null);
        var bare = refs.Where(r => r.Ref is not null && !r.Ref.EndsWith("@" + LedgerName, StringComparison.Ordinal)).ToList();
        Assert.True(
            bare.Count == 0,
            "handed out without the ledger's name:\n" + string.Join("\n", bare.Select(r => $"{r.Where}: {r.Ref}"))
        );

        Assert.True(strays.Count == 0, "stored with an address:\n" + string.Join("\n", strays.Distinct(StringComparer.Ordinal)));
    }

    [Fact(DisplayName = "On a named ledger a namespace's, tenant's, definition's and calendar's event subjects stay their names")]
    public async Task Named_subjects_keep_their_names()
    {
        var ct = TestContext.Current.CancellationToken;
        var version = (await Jobs.Namespaces.GetAsync(TestNamespace, ct))!.Version;
        Assert.Equal(
            ControlAction.Applied,
            (await Jobs.As("op-1").Namespaces.UpdateAsync(TestNamespace, version, "team-a", null, null, ct)).Action
        );
        var tenantName = Unique("named-tenant");
        var tenantId = (await Jobs.Tenants.RegisterAsync(tenantName, null, null, ct)).TenantId;
        Assert.Equal(ControlAction.Applied, (await Jobs.As("op-1").Tenants.SuspendAsync(tenantName, "hold", ct)).Action);
        var definition = await Jobs.Definitions.GetAsync(TestNamespace, "echo", ct);
        var overrides = new DefinitionPolicyOverrides(MaxAttempts: 3);
        Assert.Equal(
            ControlAction.Applied,
            (
                await DefinitionTestOps.UpdateOverridesAsync(
                    Services,
                    TestNamespace,
                    "echo",
                    definition!.Version,
                    overrides,
                    "op-1",
                    null,
                    ct
                )
            ).Action
        );
        var calendar = Unique("named-hours");
        var saved = await Jobs.Calendars.SaveDraftAsync(
            new CalendarLookup(TestNamespace, calendar),
            CalendarRole.Availability,
            CalendarTestOps.AvailabilityDefinition,
            ct: ct
        );
        Assert.Equal(ControlAction.Applied, saved.Action);

        Assert.Equal(
            TestNamespace,
            await SubjectAsync(new ListEventsQuery(JobNamespace: TestNamespace, EventCode: EventCode.NamespaceUpdated), ct)
        );
        Assert.Equal(
            tenantName,
            await SubjectAsync(new ListEventsQuery(Entity: EntityKind.Tenant, EntityId: tenantId, EventCode: EventCode.TenantSuspended), ct)
        );
        Assert.Equal(
            $"{TestNamespace}/echo",
            await SubjectAsync(new ListEventsQuery(JobNamespace: TestNamespace, EventCode: EventCode.DefinitionOverridesUpdated), ct)
        );
        Assert.Equal(
            $"{TestNamespace}/{calendar}",
            await SubjectAsync(new ListEventsQuery(JobNamespace: TestNamespace, EventCode: EventCode.CalendarDraftSaved), ct)
        );
    }

    [Fact(DisplayName = "A ref a caller mints bare equals the address its enqueue answers by Value while keeping Ledger distinct")]
    public async Task A_minted_bare_ref_is_the_bare_form_of_the_enqueued_address()
    {
        var ct = TestContext.Current.CancellationToken;
        var minted = JobRef.New();

        var enqueued = await Services
            .GetRequiredService<EnqueueJobHandler>()
            .HandleAsync(
                new EnqueueJobCommand(
                    new EnqueueJobRequest(TestNamespace, "echo", JobPayload.Json(new Echo("minted"))),
                    JobRef: minted.Value
                ),
                ct
            );

        Assert.Equal(minted, enqueued.JobRef);
        Assert.NotEqual(minted.ToString(), enqueued.JobRef.ToString());
        Assert.Null(minted.Ledger);
        Assert.Equal(minted, enqueued.JobRef.Bare);
        Assert.Equal(LedgerName, enqueued.JobRef.Ledger);
    }

    private async Task<string?> SubjectAsync(ListEventsQuery query, CancellationToken ct) =>
        Assert.Single((await Jobs.Ledger.ListEventsAsync(query, ct)).Items).Subject;

    /// <summary>
    /// Every text this fact stored that holds an address: a ref followed by an @, or the ledger's name anywhere outside
    /// the ledger's own row. Every column of every table, a byte column read as UTF-8. A table that says whose its rows
    /// are, by namespace or by job, is read for this fact's namespace, and any other is read whole, so the rows earlier
    /// runs left in the class's schema cost nothing and fail nothing.
    /// </summary>
    private async Task<List<string>> StraysAsync(string after, CancellationToken ct)
    {
        var strays = new List<string>();
        var jobs = SchemaQualifier.Qualify(Db.Provider, Db.Schema, "jobs");
        await using var connection = await Db.OpenConnectionAsync(ct);
        foreach (var entity in ActaEntitySchema.Entities)
        {
            var mine =
                entity.Columns.Any(c => c.Name == "namespace_id") ? $" WHERE namespace_id = {NamespaceId} OR namespace_id IS NULL"
                : entity.Columns.Any(c => c.Name == "job_id")
                    ? $" WHERE job_id IN (SELECT job_id FROM {jobs} WHERE namespace_id = {NamespaceId}) OR job_id IS NULL"
                : "";
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {SchemaQualifier.Qualify(Db.Provider, Db.Schema, entity.TableName)}{mine}";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var text = reader.GetValue(i) switch
                    {
                        string value => value,
                        byte[] bytes => Encoding.UTF8.GetString(bytes),
                        _ => null,
                    };
                    if (text is not null && Addressed(text) && (entity.TableName != "ledgers" || AddressedRef().IsMatch(text)))
                    {
                        strays.Add($"{entity.TableName}.{reader.GetName(i)} after {after}: {text}");
                    }
                }
            }
        }

        return strays;
    }

    /// <summary>The engine's text a producer's outbox row stores: the last relay error.</summary>
    private static IEnumerable<string> SourceStrays(OutboxRowState row) =>
        row.LastError is { } error && Addressed(error) ? [$"the outbox row's last error: {error}"] : [];

    private static bool Addressed(string text) => AddressedRef().IsMatch(text) || text.Contains(LedgerName, StringComparison.Ordinal);

    private async Task<bool> FinishedAsync(long jobId, CancellationToken ct) =>
        (await Db.From<JobStateEntity>().Where(r => r.Id == jobId).SingleOrDefaultAsync(ct))!.Status.IsFinished;

    // A due producer row for the echo job in this test's namespace.
    private OutboxSeed OutboxRow(string idempotencyKey, string? meta)
    {
        var when = DateTime.UtcNow.AddMinutes(-5);
        var input = Services
            .GetRequiredService<IJobPayloadSerializerRegistry>()
            .Resolve(JobPayloadFormat.Json.Id)
            .Serialize(new Echo("relayed"))
            .Data.ToArray();
        return new OutboxSeed(Guid.NewGuid(), TestNamespace, "echo", 1, input, idempotencyKey, null, when, when, 10, 0, Meta: meta);
    }

    // One pass of the namespace's sys.outbox slot, which applies a parked operator command first.
    private async Task RunRelayPassAsync(CancellationToken ct)
    {
        var slotId = await ScheduleTestOps.SlotIdAsync(Db, NamespaceId, "sys.outbox", ct);
        await ChaosSpecHelpers.SetReadyAsync(Db, slotId, ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(slotId, ct));
    }

    [GeneratedRegex("(?:job|wrk|alr|ldg)_[0-9a-fA-F]{32}@")]
    private static partial Regex AddressedRef();

    /// <summary>The job and alert refs every log line and scope carries, as the log fields hold them.</summary>
    private sealed class RefCapture : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<(string Name, string Value)> Refs { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            Capture(state);
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Capture(state);

        public void Dispose() { }

        private void Capture(object? state)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> fields)
            {
                return;
            }

            foreach (var (name, value) in fields)
            {
                if (name is "ActaJobRef" or "ActaAlertRef" && value is string text)
                {
                    Refs.Enqueue((name, text));
                }
            }
        }
    }
}
