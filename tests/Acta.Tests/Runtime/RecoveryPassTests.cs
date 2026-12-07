using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Acta.Tests.Runtime;

/// <summary>
/// The recovery pass over scripted database calls, for the two facts a database test cannot show cheaply: the
/// dead-worker window is handed to the store rounded up, and each wakeup is published only when its
/// own half of the pass changed something.
/// </summary>
public sealed class RecoveryPassTests
{
    [Fact]
    public async Task A_fractional_dead_after_window_is_rounded_up_before_the_lease_comes_off()
    {
        var workers = WorkerSweep();
        // 45.1s of heartbeat derives 315.7s; flooring it would tombstone a live worker early. The store takes what is left
        // of it past the default 180s lease.
        var pass = Pass(workers, ExecutionStore(), SignalStore(releases: false), TimeSpan.FromSeconds(315.7));

        await pass.RunAsync(namespaceId: 1, namespaceName: "payments", releasedWorkerIds: null, TestContext.Current.CancellationToken);

        Assert.Equal(136, Assert.Single(workers.Calls).Get(ActaSchema.Sql.PastExpirySeconds));
    }

    [Fact]
    public async Task A_pass_that_changes_nothing_publishes_no_wakeup()
    {
        var wakeups = new RecordingWakeup();
        var log = new RecordingLog();
        var pass = Pass(WorkerSweep(), ExecutionStore(), SignalStore(releases: false), wakeup: wakeups, log: log);

        var outcome = await pass.RunAsync(
            namespaceId: 1,
            namespaceName: "payments",
            releasedWorkerIds: null,
            TestContext.Current.CancellationToken
        );

        Assert.Equal((0, 0, 0), outcome);
        Assert.Empty(wakeups.Channels);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task Reclaimed_jobs_wake_the_namespace_and_its_admitter_and_a_released_parent_wakes_every_namespace()
    {
        var wakeups = new RecordingWakeup();
        // Two reclaimed leases, one of them a child that landed Failed under parent 8.
        var execution = ExecutionStore(
            reclaimed:
            [
                new ReclaimStuckJobsRow(
                    JobId: 7,
                    JobStatusCode.Failed,
                    ParentJobId: 8,
                    JobRef: Guid.CreateVersion7(),
                    LaneRepaired: false,
                    AfterWorkerId: null
                ),
                new ReclaimStuckJobsRow(
                    JobId: 11,
                    JobStatusCode.Ready,
                    ParentJobId: null,
                    JobRef: Guid.CreateVersion7(),
                    LaneRepaired: false,
                    AfterWorkerId: null
                ),
            ],
            staleLatches:
            [
                new ListStaleJobChildLatchesItem(ParentJobId: 9, ChildJobRef: Guid.CreateVersion7(), ChildStatus: JobStatusCode.Cancelled),
            ]
        );
        var log = new RecordingLog();
        var pass = Pass(WorkerSweep(marked: 3), execution, SignalStore(releases: true), wakeup: wakeups, log: log);

        var outcome = await pass.RunAsync(
            namespaceId: 1,
            namespaceName: "payments",
            releasedWorkerIds: null,
            TestContext.Current.CancellationToken
        );

        Assert.Equal((3, 2, 2), outcome);
        Assert.Equal(
            [
                WorkerWakeupChannel.WorkerNamespace("payments"),
                WorkerWakeupChannel.Admission("payments"),
                WorkerWakeupChannel.AllWorkerNamespaces,
            ],
            wakeups.Channels
        );

        // One warning per pass that changed work, so an operator tailing the log sees the crash and its recovery.
        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("dead workers marked (all namespaces): 3, jobs reclaimed: 2", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_pass_calls_until_a_call_answers_no_cursor()
    {
        var wakeups = new RecordingWakeup();
        var log = new RecordingLog();
        // A full batch, then a batch whose every row another transaction held (nothing reclaimed, a cursor all the
        // same), then a short one, which answers no cursor and ends the walk.
        var batches = new Queue<ReclaimStuckJobsRow[]>([
            [.. Reclaimed(ReclaimStuckJobsCommand.BatchSize), Cursor(4, 500)],
            [Cursor(7, 900)],
            Reclaimed(3),
        ]);
        var session = new ScriptedSession(call =>
            call.Stem switch
            {
                "ReclaimStuckJobs" => batches.Dequeue(),
                "ListStaleJobChildLatches" => Array.Empty<ListStaleJobChildLatchesItem>(),
                _ => throw new NotSupportedException(call.Stem),
            }
        );
        var execution = session.Services().GetRequiredService<ExecutionOperations>();
        var pass = Pass(WorkerSweep(), execution, SignalStore(releases: false), wakeup: wakeups, log: log);

        var outcome = await pass.RunAsync(
            namespaceId: 1,
            namespaceName: "payments",
            releasedWorkerIds: null,
            TestContext.Current.CancellationToken
        );

        Assert.Equal((0, ReclaimStuckJobsCommand.BatchSize + 3, 0), outcome);
        var calls = session.Calls.Where(c => c.Stem == "ReclaimStuckJobs").ToList();
        Assert.Equal(
            [(0, 0L), (4, 500L), (7, 900L)],
            calls.Select(c => (c.Get(ActaSchema.Sql.ReclaimAfterWorkerId), c.Get(ActaSchema.Sql.ReclaimAfterJobId)))
        );
        Assert.All(calls, c => Assert.Equal(ReclaimStuckJobsCommand.BatchSize, c.Get(ActaSchema.Sql.ReclaimBatchSize)));
        // Each call that brought jobs back announces them; the log reports the pass once, with its total.
        Assert.Equal(2, wakeups.Channels.Count(c => c == WorkerWakeupChannel.WorkerNamespace("payments")));
        Assert.Contains(
            $"jobs reclaimed: {ReclaimStuckJobsCommand.BatchSize + 3}",
            Assert.Single(log.Lines).Message,
            StringComparison.Ordinal
        );

        static ReclaimStuckJobsRow[] Reclaimed(int count) =>
            [
                .. Enumerable
                    .Range(1, count)
                    .Select(i => new ReclaimStuckJobsRow(
                        i,
                        JobStatusCode.Ready,
                        ParentJobId: null,
                        JobRef: null,
                        LaneRepaired: false,
                        AfterWorkerId: null
                    )),
            ];

        static ReclaimStuckJobsRow Cursor(int workerId, long jobId) =>
            new(jobId, ToStatus: null, ParentJobId: null, JobRef: null, LaneRepaired: false, AfterWorkerId: workerId);
    }

    [Fact]
    public async Task A_repaired_lane_alone_wakes_the_namespace()
    {
        var wakeups = new RecordingWakeup();
        var execution = ExecutionStore(
            reclaimed:
            [
                new ReclaimStuckJobsRow(
                    JobId: 12,
                    JobStatusCode.Ready,
                    ParentJobId: null,
                    JobRef: null,
                    LaneRepaired: true,
                    AfterWorkerId: null
                ),
            ]
        );
        var pass = Pass(WorkerSweep(), execution, SignalStore(releases: false), wakeup: wakeups);

        var outcome = await pass.RunAsync(
            namespaceId: 1,
            namespaceName: "payments",
            releasedWorkerIds: null,
            TestContext.Current.CancellationToken
        );

        Assert.Equal((0, 0, 0), outcome);
        Assert.Equal([WorkerWakeupChannelKind.WorkerNamespace], wakeups.Channels.Select(c => c.Kind));
    }

    private static RecoveryPass Pass(
        ScriptedSession workers,
        ExecutionOperations execution,
        SignalsOperations signals,
        TimeSpan? deadAfter = null,
        RecordingWakeup? wakeup = null,
        RecordingLog? log = null
    )
    {
        var options = new JobsOptions();
        if (deadAfter is { } window)
        {
            options.Advanced.WorkerDeadAfter = window;
        }

        return new RecoveryPass(
            signals,
            workers.Services().GetRequiredService<WorkersOperations>(),
            execution,
            Options.Create(options),
            new WorkerWakeupPublisher(wakeup ?? new()),
            log ?? new RecordingLog()
        );
    }

    private sealed class RecordingLog : ILogger<RecoveryPass>
    {
        public List<(LogLevel Level, string Message)> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        ) => Lines.Add((logLevel, formatter(state, exception)));
    }

    private sealed class RecordingWakeup : IWorkerWakeup
    {
        public List<WorkerWakeupChannel> Channels { get; } = [];

        public ValueTask WakeAsync(WorkerWakeupChannel channel, WorkerWakeupReason reason, CancellationToken ct = default)
        {
            Channels.Add(channel);
            return ValueTask.CompletedTask;
        }

        public ValueTask<WorkerWakeupWaitStatus> WaitAsync(WorkerWakeupChannel channel, TimeSpan timeout, CancellationToken ct) =>
            throw new NotSupportedException("A recovery pass never waits on a wakeup.");
    }

    // A raise that releases its parent applies and leaves it Ready; one that does not is rejected unwritten.
    private static SignalsOperations SignalStore(bool releases) =>
        new ScriptedSession(_ =>
            releases
                ? new RaiseJobSignalRow(ControlAction.Applied, JobStatusCode.Ready)
                : new RaiseJobSignalRow(ControlAction.Rejected, null)
        )
            .Services()
            .GetRequiredService<SignalsOperations>();

    // The dead-worker sweep, the pass's only worker call, reports how many workers it marked.
    private static ScriptedSession WorkerSweep(int marked = 0) => new(_ => marked);

    // The reclaim answers the rows it touched and no cursor, and the latch read its stale latches; nothing else is reached.
    private static ExecutionOperations ExecutionStore(
        ReclaimStuckJobsRow[]? reclaimed = null,
        ListStaleJobChildLatchesItem[]? staleLatches = null
    ) => new ScriptedSession(call =>
            call.Stem switch
            {
                "ReclaimStuckJobs" => reclaimed ?? [],
                "ListStaleJobChildLatches" => staleLatches ?? [],
                _ => throw new NotSupportedException(call.Stem),
            }
        ).Services().GetRequiredService<ExecutionOperations>();
}
