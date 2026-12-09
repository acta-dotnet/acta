using System.Text.Json;
using System.Threading.Channels;
using Acta.Tests.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Jobs;

/// <summary>
/// How single enqueues share a write. A job that finds a writer free is written alone at once, and one that finds
/// every writer busy is written by the next writer to finish, together with the jobs waiting beside it. A job is a
/// number here, and its outcome carries that number as its id.
/// </summary>
public sealed class EnqueueJobBatcherTests
{
    private const int MaxRows = EnqueueJobBatcher<int>.MaxRows;

    [Fact(DisplayName = "A job that finds a writer free is written alone with its caller's token")]
    public async Task A_job_that_finds_a_writer_free_is_written_alone_with_its_callers_token()
    {
        var writes = new Writes();
        using var caller = new CancellationTokenSource();

        var enqueue = writes.Batcher.EnqueueAsync(1, caller.Token);

        Assert.True(writes.Alone.TryRead(out var write));
        Assert.Equal((1, caller.Token), (write.Job, write.Token));
        write.Land();
        Assert.Equal(1, (await Within(enqueue)).JobId);
    }

    [Fact(DisplayName = "Jobs that find every writer busy are written in one batch by the next writer to finish")]
    public async Task Jobs_that_find_every_writer_busy_are_written_in_one_batch()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        var waiting = writes.Enqueue(100, 101, 102);
        Assert.False(writes.Alone.TryRead(out _));

        busy[0].Write.Land();

        var batch = await writes.NextTogetherAsync();
        Assert.Equal([100, 101, 102], batch.Jobs);
        batch.Land();
        Assert.Equal([100, 101, 102], (await Within(Task.WhenAll(waiting))).Select(outcome => outcome.JobId));
        Assert.False(writes.Alone.TryRead(out _));
    }

    [Fact(DisplayName = "A job that waited alone is written alone with its caller's token")]
    public async Task A_job_that_waited_alone_is_written_alone_with_its_callers_token()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        using var caller = new CancellationTokenSource();
        var enqueue = writes.Batcher.EnqueueAsync(100, caller.Token);

        busy[0].Write.Land();

        var write = await writes.NextAloneAsync();
        Assert.Equal((100, caller.Token), (write.Job, write.Token));
        write.Land();
        Assert.Equal(100, (await Within(enqueue)).JobId);
    }

    [Fact(DisplayName = "A caller that cancels while its job waits is answered at once and the job is never written")]
    public async Task A_caller_that_cancels_while_its_job_waits_is_never_written()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        using var caller = new CancellationTokenSource();
        var cancelled = writes.Batcher.EnqueueAsync(100, caller.Token);
        var kept = writes.Enqueue(101)[0];

        await caller.CancelAsync();
        var refusal = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(cancelled));
        Assert.Equal(caller.Token, refusal.CancellationToken);
        busy[0].Write.Land();

        // The job behind it takes the writer's place, with nothing left to batch.
        var write = await writes.NextAloneAsync();
        Assert.Equal(101, write.Job);
        write.Land();
        Assert.Equal(101, (await Within(kept)).JobId);
        Assert.False(writes.Together.TryRead(out _));
    }

    [Fact(DisplayName = "A caller whose token is already cancelled is never written and holds no writer's place")]
    public async Task A_caller_whose_token_is_already_cancelled_is_never_written()
    {
        var writes = new Writes();
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(writes.Batcher.EnqueueAsync(1, cancelled)));
        var busy = writes.FillWriters();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Within(writes.Batcher.EnqueueAsync(100, cancelled)));

        // Neither job reached a write, and the writer that finishes next has no job to hand its place to.
        busy[0].Write.Land();
        await Within(busy[0].Enqueue);
        Assert.False(writes.Alone.TryRead(out _));
        Assert.False(writes.Together.TryRead(out _));
    }

    [Fact(DisplayName = "A cancel that arrives after a batch took the job is ignored")]
    public async Task A_cancel_after_a_batch_took_the_job_is_ignored()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        using var caller = new CancellationTokenSource();
        var leader = writes.Enqueue(100)[0];
        var follower = writes.Batcher.EnqueueAsync(101, caller.Token);
        busy[0].Write.Land();
        var batch = await writes.NextTogetherAsync();

        await caller.CancelAsync();
        batch.Land();

        Assert.Equal(101, (await Within(follower)).JobId);
        Assert.Equal(100, (await Within(leader)).JobId);
    }

    [Fact(DisplayName = "A batch the database refuses sends each job to its own enqueue, which answers for it alone")]
    public async Task A_refused_batch_sends_each_job_to_its_own_enqueue()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        using var caller = new CancellationTokenSource();
        var first = writes.Enqueue(100)[0];
        var refused = writes.Batcher.EnqueueAsync(101, caller.Token);
        var last = writes.Enqueue(102)[0];
        busy[0].Write.Land();
        var batch = await writes.NextTogetherAsync();

        batch.Done.SetException(new EnqueueRejectedException(EnqueueRejectionReason.NamespaceSuspended, "refused together"));

        for (var i = 0; i < batch.Jobs.Count; i++)
        {
            var write = await writes.NextAloneAsync();
            if (write.Job == 101)
            {
                Assert.Equal(caller.Token, write.Token);
                write.Done.SetException(new EnqueueRejectedException(EnqueueRejectionReason.NamespaceSuspended, "refused alone"));
            }
            else
            {
                write.Land();
            }
        }
        Assert.Equal(100, (await Within(first)).JobId);
        Assert.Equal(102, (await Within(last)).JobId);
        Assert.Equal("refused alone", (await Assert.ThrowsAsync<EnqueueRejectedException>(() => Within(refused))).Message);
    }

    [Fact(DisplayName = "A batch that fails any other way fails every job in it, and none is written again")]
    public async Task A_failed_batch_fails_every_job_in_it_and_none_is_written_again()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        var waiting = writes.Enqueue(100, 101, 102);
        busy[0].Write.Land();
        var batch = await writes.NextTogetherAsync();
        var lost = new InvalidOperationException("connection lost");

        batch.Done.SetException(lost);

        foreach (var enqueue in waiting)
        {
            Assert.Same(lost, await Assert.ThrowsAsync<InvalidOperationException>(() => Within(enqueue)));
        }
        Assert.False(writes.Alone.TryRead(out _));
        Assert.False(writes.Together.TryRead(out _));

        // The writer's place is free for the next job.
        _ = writes.Enqueue(200);
        Assert.True(writes.Alone.TryRead(out _));
    }

    [Fact(DisplayName = "A writer that fails still hands its place to the job waiting longest")]
    public async Task A_writer_that_fails_still_hands_its_place_on()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        var enqueue = writes.Enqueue(100)[0];
        var lost = new InvalidOperationException("connection lost");

        busy[0].Write.Done.SetException(lost);

        Assert.Same(lost, await Assert.ThrowsAsync<InvalidOperationException>(() => Within(busy[0].Enqueue)));
        var write = await writes.NextAloneAsync();
        Assert.Equal(100, write.Job);
        write.Land();
        Assert.Equal(100, (await Within(enqueue)).JobId);
    }

    [Fact(DisplayName = "More waiting jobs than a batch holds are written by the writers that finish next")]
    public async Task More_waiting_jobs_than_a_batch_holds_are_written_by_the_next_writers()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        int[] jobs = [.. Enumerable.Range(100, MaxRows + 2)];
        var waiting = writes.Enqueue(jobs);

        busy[0].Write.Land();
        var full = await writes.NextTogetherAsync();
        busy[1].Write.Land();
        var rest = await writes.NextTogetherAsync();

        Assert.Equal(jobs[..MaxRows], full.Jobs);
        Assert.Equal(jobs[MaxRows..], rest.Jobs);
        full.Land();
        rest.Land();
        Assert.Equal(jobs, (await Within(Task.WhenAll(waiting))).Select(outcome => (int)outcome.JobId));
    }

    [Fact(DisplayName = "Every writer's place is free again once the jobs are written")]
    public async Task Every_writers_place_is_free_again_once_the_jobs_are_written()
    {
        var writes = new Writes();
        var busy = writes.FillWriters();
        var waited = writes.Enqueue(100)[0];
        foreach (var (write, _) in busy)
        {
            write.Land();
        }
        (await writes.NextAloneAsync()).Land();
        await Within(Task.WhenAll([waited, .. busy.Select(writer => writer.Enqueue)]));

        // As many jobs as there are writers start at once again, and the next one waits.
        writes.FillWriters();
        _ = writes.Enqueue(200);
        Assert.False(writes.Alone.TryRead(out _));
    }

    [Fact(DisplayName = "Distinct idempotency keys coalesce into one batch while colliding keys defer to the next batch")]
    public async Task Distinct_keys_coalesce_and_colliding_keys_defer()
    {
        var writes = new KeyedWrites(maxWriters: 1);
        var busy = writes.Enqueue((1, "k0"))[0];
        var busyWrite = await writes.NextAloneAsync();

        var waiting = writes.Enqueue((2, "k1"), (3, "k2"), (4, "k1"), (5, "k3"), (6, "k2"));
        busyWrite.Land();

        var firstBatch = await writes.NextTogetherAsync();
        Assert.Equal([2, 3, 5], firstBatch.Jobs.Select(j => j.Id));
        firstBatch.Land();

        var secondBatch = await writes.NextTogetherAsync();
        Assert.Equal([4, 6], secondBatch.Jobs.Select(j => j.Id));
        secondBatch.Land();

        Assert.Equal([2L, 3L, 4L, 5L, 6L], (await Within(Task.WhenAll(waiting))).Select(o => o.JobId));
        await Within(busy);
    }

    [Fact(DisplayName = "Rejected-batch follower fallbacks stay bounded by maxWriters")]
    public async Task Rejected_batch_fallbacks_stay_bounded_by_max_writers()
    {
        var writes = new KeyedWrites(maxWriters: 1);
        var busy = writes.Enqueue((1, null))[0];
        var busyWrite = await writes.NextAloneAsync();

        var waiting = writes.Enqueue((10, null), (11, null), (12, null));
        busyWrite.Land();

        var batch = await writes.NextTogetherAsync();
        batch.Done.SetException(new EnqueueRejectedException(EnqueueRejectionReason.NamespaceSuspended, "refused"));

        // With maxWriters = 1, only one fallback write may run at a time.
        for (var i = 0; i < 3; i++)
        {
            var alone = await writes.NextAloneAsync();
            Assert.False(writes.Alone.TryRead(out _));
            alone.Land();
        }

        Assert.Equal([10L, 11L, 12L], (await Within(Task.WhenAll(waiting))).Select(o => o.JobId));
        await Within(busy);
    }

    [Theory]
    [InlineData(DbProvider.Sqlite, 1)]
    [InlineData(DbProvider.SqlServer, 3)]
    [InlineData(DbProvider.Postgres, 6)]
    public void Max_writers_matches_provider_concurrency(DbProvider provider, int expected) =>
        Assert.Equal(expected, EnqueueJobHandler.DefaultMaxWritersFor(provider));

    [Fact]
    public void Deduplication_scope_mirrors_root_and_child_unique_indexes()
    {
        var (_, rootA) = JobEnqueue.Prepare(new EnqueueJobRequest("ns-a", "job") { IdempotencyKey = "k" }, "r", 64 * 1024);
        var (_, rootB) = JobEnqueue.Prepare(new EnqueueJobRequest("ns-b", "job") { IdempotencyKey = "k" }, "r", 64 * 1024);
        var (_, childA) = JobEnqueue.Prepare(
            new EnqueueJobRequest("ns-a", "job") { IdempotencyKey = "k", ParentJobId = 42 },
            "r",
            64 * 1024
        );
        var (_, childB) = JobEnqueue.Prepare(
            new EnqueueJobRequest("ns-b", "job") { IdempotencyKey = "k", ParentJobId = 42 },
            "r",
            64 * 1024
        );

        Assert.NotEqual(EnqueueJobHandler.DeduplicationScope(rootA), EnqueueJobHandler.DeduplicationScope(rootB));
        Assert.Equal(EnqueueJobHandler.DeduplicationScope(childA), EnqueueJobHandler.DeduplicationScope(childB));
    }

    [Fact(DisplayName = "Keyed enqueues share writes through their own batcher, so a busy unkeyed writer never holds one up")]
    public async Task Keyed_enqueues_share_writes_apart_from_unkeyed_ones()
    {
        var ct = TestContext.Current.CancellationToken;

        // Hold the unkeyed batcher's sole writer (SQLite's bound is one) on an unkeyed write; a keyed enqueue takes the
        // keyed batcher's own writer and lands at once.
        var unkeyedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUnkeyed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextId = 0L;

        var session = new ScriptedSession(
            async (call, _) =>
            {
                if (call.Stem == "EnqueueJob")
                {
                    if (!Keyed(call))
                    {
                        unkeyedStarted.TrySetResult();
                        await releaseUnkeyed.Task;
                    }
                    return new EnqueueJobRow(0, Interlocked.Increment(ref nextId), JobRef.New(), EnqueueJobAction.Inserted);
                }

                return Enumerable
                    .Range(0, RowCount(call))
                    .Select(i => new EnqueueJobsRow(i, Interlocked.Increment(ref nextId), JobRef.New(), EnqueueJobAction.Inserted))
                    .ToArray();
            }
        );

        var (enqueueJob, enqueueJobs) = Handlers(session);

        var blocker = enqueueJob.HandleAsync(new EnqueueJobCommand(new EnqueueJobRequest("ns", "job"), Batch: enqueueJobs), ct);
        await Within(unkeyedStarted.Task);

        // Two unkeyed followers queue behind the busy writer so they coalesce into one batch when it frees.
        var follower1 = enqueueJob.HandleAsync(new EnqueueJobCommand(new EnqueueJobRequest("ns", "job"), Batch: enqueueJobs), ct);
        var follower2 = enqueueJob.HandleAsync(new EnqueueJobCommand(new EnqueueJobRequest("ns", "job"), Batch: enqueueJobs), ct);

        // The keyed enqueue completes while the unkeyed batcher's only writer is occupied.
        var keyed = enqueueJob.HandleAsync(
            new EnqueueJobCommand(new EnqueueJobRequest("ns", "job") { IdempotencyKey = "k-own" }, Batch: enqueueJobs),
            ct
        );
        Assert.Equal(EnqueueJobAction.Inserted, (await Within(keyed)).Action);
        var calls = CallsOf(session);
        Assert.Single(calls, call => call.Stem == "EnqueueJob" && Keyed(call));
        Assert.Single(calls, call => call.Stem == "EnqueueJob" && !Keyed(call));
        Assert.False(blocker.IsCompleted);

        releaseUnkeyed.TrySetResult();
        await Within(Task.WhenAll(blocker, follower1, follower2));
        Assert.Single(CallsOf(session), call => call.Stem == "EnqueueJobs");
    }

    [Fact(DisplayName = "Keyed enqueues that find the keyed writer busy coalesce into one batch")]
    public async Task Keyed_enqueues_behind_a_busy_writer_coalesce_into_one_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new ScriptedSession(
            async (call, _) =>
            {
                if (call.Stem == "EnqueueJob")
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task;
                    return new EnqueueJobRow(0, 1, JobRef.New(), EnqueueJobAction.Inserted);
                }

                return Enumerable
                    .Range(0, RowCount(call))
                    .Select(i => new EnqueueJobsRow(i, 10 + i, JobRef.New(), EnqueueJobAction.Inserted))
                    .ToArray();
            }
        );
        var (enqueueJob, enqueueJobs) = Handlers(session);
        Task<EnqueueJobResponse> Enqueue(string key) =>
            enqueueJob.HandleAsync(
                new EnqueueJobCommand(new EnqueueJobRequest("ns", "job") { IdempotencyKey = key }, Batch: enqueueJobs),
                ct
            );

        // SQLite's bound is one keyed writer: the first job takes it, and the two behind it wait for it.
        var first = Enqueue("k0");
        await Within(firstStarted.Task);
        var waiting = new[] { Enqueue("k1"), Enqueue("k2") };
        releaseFirst.TrySetResult();

        await Within(Task.WhenAll([first, .. waiting]));
        var batch = Assert.Single(CallsOf(session), call => call.Stem == "EnqueueJobs");
        Assert.Equal(2, RowCount(batch));
    }

    [Fact]
    public async Task EnqueueJobsHandler_reports_jobs_index_in_item_validation_errors()
    {
        var session = new ScriptedSession(_ => throw new NotSupportedException());
        var (enqueueJob, enqueueJobs) = Handlers(session);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            enqueueJobs.HandleAsync(
                new EnqueueJobsCommand([new EnqueueJobRequest("ns", "valid-job"), new EnqueueJobRequest("ns", "INVALID JOB NAME")]),
                TestContext.Current.CancellationToken
            )
        );

        Assert.Contains("jobs[1]", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("requests[1]", ex.Message, StringComparison.Ordinal);
    }

    private sealed class KeyedWrites
    {
        private readonly Channel<(int Id, TaskCompletionSource<EnqueueJobResponse> Done)> _alone = Channel.CreateUnbounded<(
            int,
            TaskCompletionSource<EnqueueJobResponse>
        )>();
        private readonly Channel<(
            IReadOnlyList<(int Id, string? Key)> Jobs,
            TaskCompletionSource<IReadOnlyList<EnqueueJobResponse>> Done
        )> _together = Channel.CreateUnbounded<(IReadOnlyList<(int, string?)>, TaskCompletionSource<IReadOnlyList<EnqueueJobResponse>>)>();

        public KeyedWrites(int maxWriters) =>
            Batcher = new(
                (job, _) =>
                {
                    var done = new TaskCompletionSource<EnqueueJobResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _alone.Writer.TryWrite((job.Id, done));
                    return done.Task;
                },
                jobs =>
                {
                    var done = new TaskCompletionSource<IReadOnlyList<EnqueueJobResponse>>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    );
                    _together.Writer.TryWrite((jobs, done));
                    return done.Task;
                },
                maxWriters,
                static job => job.Key is { } key ? ("ns", 0L, key) : null
            );

        public EnqueueJobBatcher<(int Id, string? Key)> Batcher { get; }

        public ChannelReader<(int Id, TaskCompletionSource<EnqueueJobResponse> Done)> Alone => _alone.Reader;

        public Task<EnqueueJobResponse>[] Enqueue(params (int Id, string? Key)[] jobs) =>
            [.. jobs.Select(job => Batcher.EnqueueAsync(job, CancellationToken.None))];

        public async Task<KeyedAlone> NextAloneAsync()
        {
            var (id, done) = await Within(_alone.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask());
            return new(id, done);
        }

        public async Task<KeyedTogether> NextTogetherAsync()
        {
            var (jobs, done) = await Within(_together.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask());
            return new(jobs, done);
        }

        public readonly record struct KeyedAlone(int Id, TaskCompletionSource<EnqueueJobResponse> Done)
        {
            public void Land() => Done.SetResult(Outcome(Id));
        }

        public readonly record struct KeyedTogether(
            IReadOnlyList<(int Id, string? Key)> Jobs,
            TaskCompletionSource<IReadOnlyList<EnqueueJobResponse>> Done
        )
        {
            public void Land() => Done.SetResult([.. Jobs.Select(j => Outcome(j.Id))]);
        }
    }

    private static EnqueueJobResponse Outcome(int job) => new(job, JobRef.New(), EnqueueJobAction.Inserted);

    /// <summary>The task, bounded so that a job nothing writes fails its test.</summary>
    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    /// <inheritdoc cref="Within{T}(Task{T})"/>
    private static Task Within(Task task) => task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

    /// <summary>The two enqueue handlers over <paramref name="session"/>, from the graph the host builds.</summary>
    private static (EnqueueJobHandler EnqueueJob, EnqueueJobsHandler EnqueueJobs) Handlers(ScriptedSession session)
    {
        var services = session.Services();
        return (services.GetRequiredService<EnqueueJobHandler>(), services.GetRequiredService<EnqueueJobsHandler>());
    }

    /// <summary>The calls the session has recorded so far, read under its lock.</summary>
    private static BoundCall[] CallsOf(ScriptedSession session)
    {
        lock (session.Calls)
        {
            return [.. session.Calls];
        }
    }

    private static bool Keyed(BoundCall call) => call.Parameters["p_idempotency_key"] is string;

    private static int RowCount(BoundCall call) => JsonDocument.Parse((string)call.Parameters["p_rows"]!).RootElement.GetArrayLength();

    /// <summary>A write of one job, with the token it was given, that the test ends.</summary>
    private sealed record WriteAlone(int Job, TaskCompletionSource<EnqueueJobResponse> Done, CancellationToken Token)
    {
        public void Land() => Done.SetResult(Outcome(Job));
    }

    /// <summary>A write of several jobs that the test ends.</summary>
    private sealed record WriteTogether(IReadOnlyList<int> Jobs, TaskCompletionSource<IReadOnlyList<EnqueueJobResponse>> Done)
    {
        public void Land() => Done.SetResult([.. Jobs.Select(Outcome)]);
    }

    /// <summary>A batcher whose writes the test sees start and then ends.</summary>
    private sealed class Writes
    {
        private readonly Channel<WriteAlone> _alone = Channel.CreateUnbounded<WriteAlone>();
        private readonly Channel<WriteTogether> _together = Channel.CreateUnbounded<WriteTogether>();

        private const int WriterLimit = 16;

        public Writes() =>
            Batcher = new(
                (job, ct) =>
                {
                    var write = new WriteAlone(job, new(TaskCreationOptions.RunContinuationsAsynchronously), ct);
                    _alone.Writer.TryWrite(write);
                    return write.Done.Task;
                },
                jobs =>
                {
                    var write = new WriteTogether(jobs, new(TaskCreationOptions.RunContinuationsAsynchronously));
                    _together.Writer.TryWrite(write);
                    return write.Done.Task;
                },
                WriterLimit
            );

        public EnqueueJobBatcher<int> Batcher { get; }

        public ChannelReader<WriteAlone> Alone => _alone.Reader;

        public ChannelReader<WriteTogether> Together => _together.Reader;

        public Task<WriteAlone> NextAloneAsync() => Within(Alone.ReadAsync(TestContext.Current.CancellationToken).AsTask());

        public Task<WriteTogether> NextTogetherAsync() => Within(Together.ReadAsync(TestContext.Current.CancellationToken).AsTask());

        /// <summary>Enqueues the jobs in order, none with a token to cancel it.</summary>
        public Task<EnqueueJobResponse>[] Enqueue(params int[] jobs) =>
            [.. jobs.Select(job => Batcher.EnqueueAsync(job, CancellationToken.None))];

        /// <summary>Enqueues one job per writer; each starts its write before its enqueue returns.</summary>
        public List<(WriteAlone Write, Task<EnqueueJobResponse> Enqueue)> FillWriters()
        {
            var busy = new List<(WriteAlone, Task<EnqueueJobResponse>)>();
            for (var job = 1; job <= WriterLimit; job++)
            {
                var enqueue = Batcher.EnqueueAsync(job, CancellationToken.None);
                Assert.True(Alone.TryRead(out var write), $"job {job} found no free writer");
                busy.Add((write, enqueue));
            }

            return busy;
        }
    }
}
