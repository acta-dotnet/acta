using System.Threading.Channels;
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

    private static EnqueueJobResponse Outcome(int job) => new(job, JobRef.New(), EnqueueJobAction.Inserted);

    /// <summary>The task, bounded so that a job nothing writes fails its test.</summary>
    private static Task<T> Within<T>(Task<T> task) => task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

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
                }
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
            for (var job = 1; job <= EnqueueJobBatcher<int>.MaxWriters; job++)
            {
                var enqueue = Batcher.EnqueueAsync(job, CancellationToken.None);
                Assert.True(Alone.TryRead(out var write), $"job {job} found no free writer");
                busy.Add((write, enqueue));
            }

            return busy;
        }
    }
}
