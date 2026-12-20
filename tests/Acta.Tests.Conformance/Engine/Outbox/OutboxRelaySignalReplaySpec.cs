using System.Text.Json;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Conformance.Engine.Outbox;

/// <summary>
/// An operator command's plan, stored in its own row before the source changes, bounds every later pass over it. A
/// pass that replays the command after a crash between its source change and its evidence records one event naming
/// the planned rows and changes no row quarantined since, and a pass that read the command before another planned it
/// stops before the source. A command that names its rows is bounded by them from its park: no row quarantined after
/// the operator read the list is in its plan.
/// </summary>
[ConformanceSpec(
    "outbox-signal.replay",
    "A replayed operator command records one event and changes only its planned rows",
    Area = "Outbox",
    Contract = "A command replayed after a crash before its evidence records one event naming its planned rows, and a pass that loses the plan never touches the source."
)]
public sealed class OutboxRelaySignalReplaySpec : OutboxRelayIntegrationBase
{
    [Fact(DisplayName = "A requeue replayed after a crash before its evidence records one event for its planned rows only")]
    public async Task Replay_after_a_crash_records_one_event_for_the_planned_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        var signals = Services.GetRequiredService<OutboxOperations>();
        var first = EchoRow(Unique("replay-first"), status: 90, failureCount: 5);
        var second = EchoRow(Unique("replay-second"), status: 90, failureCount: 5);
        await Fixture.SeedOutboxRowAsync(SourceTable, first);
        await Fixture.SeedOutboxRowAsync(SourceTable, second);
        var slotJobId = await SeedSlotJobAsync(ct);
        // No reason given, so the evidence is the applied rows alone.
        Assert.Equal(1, await ParkAsync(slotJobId, OutboxSignalNames.Requeue, "", null, ct));

        // The crashing pass plans and requeues, then dies before the statement that records and consumes.
        var crashing = ActivatorUtilities.CreateInstance<OutboxOperations>(
            Services,
            new ConsumeOutboxSignalHandler(
                new HookedSession(Services.GetRequiredService<IDbSession>(), _ => throw new InvalidOperationException("crashed"))
            )
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OutboxSignalApplier(SourceStore, crashing).ApplyAsync(slotJobId, ct));
        Assert.Equal((byte)OutboxStatus.Pending, (await Fixture.ReadOutboxRowAsync(SourceTable, first.JobRef)).StatusCode);
        Assert.Equal((byte)OutboxStatus.Pending, (await Fixture.ReadOutboxRowAsync(SourceTable, second.JobRef)).StatusCode);

        var later = EchoRow(Unique("replay-later"), status: 90, failureCount: 5);
        await Fixture.SeedOutboxRowAsync(SourceTable, later);

        Assert.Equal((2, 0), await new OutboxSignalApplier(SourceStore, signals).ApplyAsync(slotJobId, ct));

        Assert.Null(await signals.GetOutboxSignalAsync(slotJobId, OutboxSignalNames.Requeue, ct));
        Assert.Equal((byte)OutboxStatus.Quarantined, (await Fixture.ReadOutboxRowAsync(SourceTable, later.JobRef)).StatusCode);
        var evidence = Assert.Single(await SlotEventsAsync(slotJobId, ct));
        Assert.StartsWith("2 row(s): [", evidence.EventMessage, StringComparison.Ordinal);
        Assert.Contains(new JobRef(first.JobRef).ToString(), evidence.EventMessage, StringComparison.Ordinal);
        Assert.Contains(new JobRef(second.JobRef).ToString(), evidence.EventMessage, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A discard that crashed before its evidence is never replaced by a newer one, so its deletion keeps its event")]
    public async Task Planned_discard_is_never_replaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var signals = Services.GetRequiredService<OutboxOperations>();
        var first = EchoRow(Unique("discard-first"), status: 90, failureCount: 5);
        var second = EchoRow(Unique("discard-second"), status: 90, failureCount: 5);
        await Fixture.SeedOutboxRowAsync(SourceTable, first);
        await Fixture.SeedOutboxRowAsync(SourceTable, second);
        var slotJobId = await SeedSlotJobAsync(ct);
        Assert.Equal(1, await ParkAsync(slotJobId, OutboxSignalNames.Discard, "first row", [first.JobRef], ct));

        // The crashing pass plans and deletes, then dies before the statement that records and consumes.
        var crashing = ActivatorUtilities.CreateInstance<OutboxOperations>(
            Services,
            new ConsumeOutboxSignalHandler(
                new HookedSession(Services.GetRequiredService<IDbSession>(), _ => throw new InvalidOperationException("crashed"))
            )
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OutboxSignalApplier(SourceStore, crashing).ApplyAsync(slotJobId, ct));
        Assert.False((await Fixture.ReadOutboxRowAsync(SourceTable, first.JobRef)).Exists);

        var newer = await AdmitAsync(slotJobId, OutboxSignalNames.Discard, "second row", [second.JobRef], ct);
        Assert.Equal((byte)ControlAction.Rejected, newer.Action);

        Assert.Equal((0, 1), await new OutboxSignalApplier(SourceStore, signals).ApplyAsync(slotJobId, ct));
        var evidence = Assert.Single(await SlotEventsAsync(slotJobId, ct));
        Assert.Equal($"first row - 1 row(s): [{new JobRef(first.JobRef)}]", evidence.EventMessage);
        Assert.Equal((byte)OutboxStatus.Quarantined, (await Fixture.ReadOutboxRowAsync(SourceTable, second.JobRef)).StatusCode);
    }

    [Fact(DisplayName = "A stale command no pass has planned is replaced by a newer one")]
    public async Task Stale_unplanned_command_is_replaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var signals = Services.GetRequiredService<OutboxOperations>();
        var slotJobId = await SeedSlotJobAsync(ct);
        Assert.Equal(1, await ParkAsync(slotJobId, OutboxSignalNames.Discard, "first", [Guid.NewGuid()], ct));

        var newer = await AdmitAsync(slotJobId, OutboxSignalNames.Discard, "second", [Guid.NewGuid()], ct);

        Assert.Equal((byte)ControlAction.Applied, newer.Action);
        var pending = (await signals.GetOutboxSignalAsync(slotJobId, OutboxSignalNames.Discard, ct))!.Signal.Value;
        Assert.Equal("second", JsonSerializer.Deserialize(pending, OutboxSignalJsonContext.Default.OutboxSignalPayload)!.ReasonMessage);
    }

    [Fact(DisplayName = "A parked value that holds no command is consumed unapplied and leaves its trail")]
    public async Task Value_holding_no_command_is_consumed_unapplied()
    {
        var ct = TestContext.Current.CancellationToken;
        var signals = Services.GetRequiredService<OutboxOperations>();
        var row = EchoRow(Unique("no-command"), status: 90, failureCount: 5);
        await Fixture.SeedOutboxRowAsync(SourceTable, row);
        var slotJobId = await SeedSlotJobAsync(ct);
        // JSON null: every provider stores it, and it reads as no command.
        var parked = await Services
            .GetRequiredService<ParkOutboxSignalHandler>()
            .AdmitAsync(slotJobId, OutboxSignalNames.Requeue, "null"u8.ToArray(), DateTime.UtcNow.AddHours(1), ct);
        Assert.Equal((byte)ControlAction.Applied, parked.Action);

        Assert.Equal((0, 0), await new OutboxSignalApplier(SourceStore, signals).ApplyAsync(slotJobId, ct));

        Assert.Null(await signals.GetOutboxSignalAsync(slotJobId, OutboxSignalNames.Requeue, ct));
        Assert.Equal((byte)OutboxStatus.Quarantined, (await Fixture.ReadOutboxRowAsync(SourceTable, row.JobRef)).StatusCode);
        Assert.Equal("Malformed operator command discarded unapplied.", Assert.Single(await SlotEventsAsync(slotJobId, ct)).EventMessage);
    }

    [Fact(DisplayName = "A pass that read the command before another pass planned it never touches the source")]
    public async Task Pass_that_loses_the_plan_never_touches_the_source()
    {
        var ct = TestContext.Current.CancellationToken;
        var signals = Services.GetRequiredService<OutboxOperations>();
        var row = EchoRow(Unique("lost-first"), status: 90, failureCount: 5);
        await Fixture.SeedOutboxRowAsync(SourceTable, row);
        var slotJobId = await SeedSlotJobAsync(ct);
        Assert.Equal(1, await ParkAsync(slotJobId, OutboxSignalNames.Requeue, "every quarantined row", null, ct));

        // The stale pass reads the command, then holds before it reads the rows to plan.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleStore = new HookedOutboxStore(SourceConnection)
        {
            BeforeListIds = async () =>
            {
                reached.TrySetResult();
                await release.Task;
            },
            BeforeRequeue = () => throw new InvalidOperationException("the stale pass touched the source"),
        };
        var stale = new OutboxSignalApplier(staleStore.Source, signals).ApplyAsync(slotJobId, ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal((1, 0), await new OutboxSignalApplier(SourceStore, signals).ApplyAsync(slotJobId, ct));
        var later = EchoRow(Unique("lost-later"), status: 90, failureCount: 5);
        await Fixture.SeedOutboxRowAsync(SourceTable, later);

        release.SetResult();
        Assert.Equal((0, 0), await stale);

        Assert.Equal((byte)OutboxStatus.Quarantined, (await Fixture.ReadOutboxRowAsync(SourceTable, later.JobRef)).StatusCode);
        Assert.Single(await SlotEventsAsync(slotJobId, ct));
    }

    [Theory(
        DisplayName = "A command that names its rows changes those alone, through a crash and its replay, whatever is quarantined around it"
    )]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Named_rows_alone_change_whatever_else_is_quarantined(bool discard)
    {
        var ct = TestContext.Current.CancellationToken;
        var signals = Services.GetRequiredService<OutboxOperations>();
        var a = await QuarantineAsync("named-a");
        var b = await QuarantineAsync("named-b");
        var slotJobId = await SeedSlotJobAsync(ct);
        // One row is quarantined after the operator read the list and before the command parks, one between the park and
        // the pass that applies it, and one after that pass crashed.
        var beforePark = await QuarantineAsync("before-park");
        var verb = discard ? OutboxSignalNames.Discard : OutboxSignalNames.Requeue;
        Assert.Equal(1, await ParkAsync(slotJobId, verb, "reviewed", [a.JobRef, b.JobRef], ct));
        var afterPark = await QuarantineAsync("after-park");

        // The crashing pass plans and changes the source, then dies before the statement that records and consumes.
        var crashing = ActivatorUtilities.CreateInstance<OutboxOperations>(
            Services,
            new ConsumeOutboxSignalHandler(
                new HookedSession(Services.GetRequiredService<IDbSession>(), _ => throw new InvalidOperationException("crashed"))
            )
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OutboxSignalApplier(SourceStore, crashing).ApplyAsync(slotJobId, ct));
        var afterCrash = await QuarantineAsync("after-crash");

        Assert.Equal(discard ? (0, 2) : (2, 0), await new OutboxSignalApplier(SourceStore, signals).ApplyAsync(slotJobId, ct));

        foreach (var named in (OutboxSeed[])[a, b])
        {
            var row = await Fixture.ReadOutboxRowAsync(SourceTable, named.JobRef);
            Assert.Equal(!discard, row.Exists);
            Assert.True(discard || row.StatusCode == (byte)OutboxStatus.Pending);
        }

        foreach (var other in (OutboxSeed[])[beforePark, afterPark, afterCrash])
        {
            Assert.Equal((byte)OutboxStatus.Quarantined, (await Fixture.ReadOutboxRowAsync(SourceTable, other.JobRef)).StatusCode);
        }

        var evidence = Assert.Single(await SlotEventsAsync(slotJobId, ct));
        Assert.StartsWith("reviewed - 2 row(s): [", evidence.EventMessage, StringComparison.Ordinal);
        Assert.Contains(new JobRef(a.JobRef).ToString(), evidence.EventMessage, StringComparison.Ordinal);
        Assert.Contains(new JobRef(b.JobRef).ToString(), evidence.EventMessage, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "A discard of named rows deletes the ones still quarantined, where another row took the place of one that left")]
    public async Task Named_discard_follows_its_rows_not_their_count()
    {
        var ct = TestContext.Current.CancellationToken;
        var signals = Services.GetRequiredService<OutboxOperations>();
        var left = await QuarantineAsync("left");
        var stayed = await QuarantineAsync("stayed");
        var slotJobId = await SeedSlotJobAsync(ct);
        Assert.Equal(1, await ParkAsync(slotJobId, OutboxSignalNames.Discard, "reviewed", [left.JobRef, stayed.JobRef], ct));
        // One named row leaves the quarantine, by a requeue the pass applies first, and another row enters it: the source
        // counts two quarantined rows, as it did when the operator read them.
        Assert.Equal(1, await ParkAsync(slotJobId, OutboxSignalNames.Requeue, "", [left.JobRef], ct));
        var entered = await QuarantineAsync("entered");

        Assert.Equal((1, 1), await new OutboxSignalApplier(SourceStore, signals).ApplyAsync(slotJobId, ct));

        Assert.Equal((byte)OutboxStatus.Pending, (await Fixture.ReadOutboxRowAsync(SourceTable, left.JobRef)).StatusCode);
        Assert.False((await Fixture.ReadOutboxRowAsync(SourceTable, stayed.JobRef)).Exists);
        Assert.Equal((byte)OutboxStatus.Quarantined, (await Fixture.ReadOutboxRowAsync(SourceTable, entered.JobRef)).StatusCode);
        Assert.Contains(await SlotEventsAsync(slotJobId, ct), e => e.EventMessage == $"reviewed - 1 row(s): [{new JobRef(stayed.JobRef)}]");
    }

    private async Task<OutboxSeed> QuarantineAsync(string name)
    {
        var row = EchoRow(Unique(name), status: 90, failureCount: 5);
        await Fixture.SeedOutboxRowAsync(SourceTable, row);
        return row;
    }

    private async Task<IReadOnlyList<EventEntity>> SlotEventsAsync(long slotJobId, CancellationToken ct) =>
        await Db.From<EventEntity>().Where(e => e.EntityCode == EntityKind.Job && e.EntityId == slotJobId).ToListAsync(ct);

    // Admits a new command as an operator's park does, with every pending command past the worker-dead window.
    private Task<ParkOutboxSignalResponse> AdmitAsync(
        long slotJobId,
        string name,
        string reasonMessage,
        IReadOnlyList<Guid> jobRefs,
        CancellationToken ct
    ) =>
        Services
            .GetRequiredService<ParkOutboxSignalHandler>()
            .AdmitAsync(
                slotJobId,
                name,
                JsonSerializer.SerializeToUtf8Bytes(
                    new OutboxSignalPayload(Guid.NewGuid(), "marko", reasonMessage, jobRefs),
                    OutboxSignalJsonContext.Default.OutboxSignalPayload
                ),
                DateTime.UtcNow.AddHours(1),
                ct
            );
}
