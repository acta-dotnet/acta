using System.Data.Common;
using Acta.Sqlite;
using Acta.Tests.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acta.Tests.Context;

public sealed class StepAdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preparation_is_inside_the_turn_and_closing_waits_for_it(bool throughJobs)
    {
        using var services = new ScriptedSession(_ => throw new NotSupportedException()).Services();
        var jobs = services.GetRequiredService<JobsOperations>();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var step = new StepContext(1, _ => Task.FromResult<DbTransaction>(connection.BeginTransaction()), jobs: jobs);
        step.Enter();
        var tx = await step.GetDbTransactionAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var finish = new ManualResetEventSlim();
        Task? nested = null;
        void Configure(JobEnqueueOptionsBuilder options)
        {
            nested = step.GetDbTransactionAsync();
            entered.SetResult();
            if (!finish.Wait(Guard, Ct))
            {
                throw new TimeoutException();
            }
            throw new ArgumentException("bad options");
        }
        var pending = Task.Run(
            async () => await (throughJobs ? jobs.EnqueueAsync(tx, 1, Configure, Ct) : step.EnqueueAsync(1, Configure)),
            Ct
        );
        await entered.Task.WaitAsync(Guard, Ct);
        var ended = step.SealAsync();
        try
        {
            Assert.False(ended.IsCompleted);
        }
        finally
        {
            finish.Set();
        }
        await ended.WaitAsync(Guard, Ct);
        await Assert.ThrowsAsync<ArgumentException>(() => pending);
        await Assert.ThrowsAsync<InvalidOperationException>(() => nested!);
        step.CheckForCommit();
        await step.EndAsync();
    }

    [Theory]
    [InlineData("attempt")]
    [InlineData("caller")]
    [InlineData("failure")]
    public async Task A_waiting_turn_runs_after_failure_unless_cancelled(string mode)
    {
        using var attempt = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var gate = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var db = new ScriptedSession(async (call, _) => call.Get(ActaSchema.Sequence.SequenceName) == "first" ? await gate.Task : 2L);
        using var services = db.Services();
        var jobs = services.GetRequiredService<JobsOperations>();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var step = new StepContext(1, _ => Task.FromResult<DbTransaction>(connection.BeginTransaction()), jobs: jobs, ct: attempt.Token);
        step.Enter();
        var tx = await step.GetDbTransactionAsync();
        var first = step.NextSequenceAsync("first");
        async Task<long> NextAsync() => await jobs.Sequences.NextAsync(tx, "second", caller.Token);
        var second = NextAsync();
        var third = step.GetDbConnectionAsync();
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        if (mode == "failure")
        {
            gate.SetException(new TimeoutException());
            await Assert.ThrowsAsync<TimeoutException>(() => first);
            Assert.Equal(2, await second);
        }
        else
        {
            await (mode == "attempt" ? attempt : caller).CancelAsync();
            gate.SetResult(1);
            Assert.Equal(1, await first);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        }
        if (mode == "attempt")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        }
        else
        {
            Assert.Same(connection, await third);
        }
        Assert.Equal(mode == "failure" ? 2 : 1, db.Calls.Count);
        await step.EndAsync();
    }

    [Fact]
    public async Task A_waiting_batch_and_request_keep_the_submitted_rows_and_tags()
    {
        var gate = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var db = new ScriptedSession(
            async (call, _) =>
                call.Stem == "NextSequence" ? await gate.Task : new EnqueueJobRow(0, 7, JobRef.New(), EnqueueJobAction.Inserted)
        );
        using var services = db.Services();
        var jobs = services.GetRequiredService<JobsOperations>();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var step = new StepContext(1, _ => Task.FromResult<DbTransaction>(connection.BeginTransaction()), jobs: jobs);
        step.Enter();
        var tx = await step.GetDbTransactionAsync();
        var first = step.NextSequenceAsync("first");
        var tags = new List<TagInput> { new("ok", "value") };
        var request = new EnqueueJobRequest("test", "send", Tags: tags);
        var requests = new List<EnqueueJobRequest> { request };
        async Task<EnqueueJobsResponse> BatchAsync() => await jobs.EnqueueJobsAsync(tx, requests, Ct);
        async Task<EnqueueJobResponse> SingleAsync() => await jobs.EnqueueAsync(tx, request, Ct);
        var batch = BatchAsync();
        var single = SingleAsync();
        var own = step.EnqueueAsync(request);
        requests.Clear();
        tags.Add(new TagInput("bad/name", "value"));
        gate.SetResult(1);
        await first;
        Assert.Single((await batch).Jobs);
        await single;
        await own;
        step.CheckForCommit();
        await step.EndAsync();
    }

    [Theory]
    [InlineData("trigger")]
    [InlineData("outbox")]
    [InlineData("enqueue")]
    [InlineData("batch")]
    [InlineData("options")]
    [InlineData("call")]
    [InlineData("floor")]
    [InlineData("read")]
    [InlineData("next")]
    public async Task An_independent_write_or_sequence_access_is_refused_before_validation(string mode)
    {
        var db = new ScriptedSession(_ => throw new NotSupportedException());
        using var services = db.Services();
        var jobs = services.GetRequiredService<IJobs>();
        var step = new StepContext(1, _ => throw new NotSupportedException());
        using var other = new SqliteConnection("Data Source=:memory:");
        other.Open();
        using var tx = other.BeginTransaction();
        step.Enter();
        await Assert.ThrowsAsync<NotSupportedException>(() => step.GetDbTransactionAsync());
        var bad = new EnqueueJobRequest("bad/name", "send");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            mode switch
            {
                "trigger" => jobs.Schedules.TriggerAsync(new ScheduleLookup("test", "send", "daily"), ct: Ct),
                "outbox" => tx.AddToActaOutboxAsync(bad, ct: Ct),
                "enqueue" => jobs.EnqueueAsync(bad, Ct),
                "batch" => jobs.EnqueueJobsAsync([bad], Ct),
                "options" => jobs.EnqueueAsync(1, _ => throw new ArgumentException(), Ct),
                "call" => jobs.CallAsync(1, TimeSpan.FromSeconds(-3), ct: Ct),
                "floor" => jobs.Sequences.EnsureAsync("bad/name", -1, Ct),
                "read" => jobs.Sequences.GetCurrentAsync("bad/name", Ct),
                _ => jobs.Sequences.NextAsync("bad/name", Ct),
            }
        );
        step.CheckForCommit();
        Assert.Empty(db.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transactional_enqueues_honor_both_tokens_during_the_command(bool cancelAttempt)
    {
        using var attempt = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var db = new ScriptedSession(
            async (_, token) =>
            {
                entered.SetResult();
                await Task.Delay(Guard, token);
                throw new TimeoutException();
            }
        );
        using var services = db.Services();
        var jobs = services.GetRequiredService<JobsOperations>();
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var step = new StepContext(1, _ => Task.FromResult<DbTransaction>(connection.BeginTransaction()), jobs: jobs, ct: attempt.Token);
        step.Enter();
        var tx = await step.GetDbTransactionAsync();
        async Task SendAsync() => await jobs.EnqueueAsync(tx, new EnqueueJobRequest("test", "send"), caller.Token);
        var pending = SendAsync();
        await entered.Task.WaitAsync(Guard, Ct);
        await (cancelAttempt ? attempt : caller).CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        step.CheckForCommit();
        await step.EndAsync();
    }
}
