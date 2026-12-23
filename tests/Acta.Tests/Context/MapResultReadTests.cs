using System.Globalization;
using Xunit;

namespace Acta.Tests.Context;

/// <summary>
/// A typed map reads its children's results 128 to a read. A child the read answers takes no read of its own, and a
/// child it leaves out is read alone, as every child is where the context has no such read. The recording context
/// numbers the children from 1 in item order, so the child of item <c>n</c> is job <c>n + 1</c>, and here its latch
/// names execution <c>100 + n</c>.
/// </summary>
public sealed class MapResultReadTests
{
    private sealed record Input(int N);

    private static JobCall<Input, string> Call(int n) => new(new JobContract("test-ns", "probe", JobPayloadFormat.Json), new Input(n));

    /// <summary>The execution the latch of the child named <c>m/n</c> names.</summary>
    private static long? Execution(string child) => 100 + long.Parse(child.AsSpan(2), CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(128, 1)]
    [InlineData(129, 2)]
    [InlineData(1000, 8)]
    public async Task A_typed_map_reads_its_childrens_results_128_to_a_read(int children, int reads)
    {
        var ctx = new BatchContext { LatchExecution = Execution };

        var map = await ctx.MapAsync("m", Enumerable.Range(0, children), n => n, Call);

        Assert.Equal(reads, ctx.Reads.Count);
        Assert.Equal(Enumerable.Range(0, children).Select(n => ((long)n + 1, 100L + n)).Chunk(128), ctx.Reads);
        Assert.Empty(ctx.ChildResultReads);
        Assert.Equal(
            Enumerable.Range(0, children).Select(n => (n, (long)n + 1, $"batch:{n + 1}")),
            map.Items.Select(item => (item.Key, item.Outcome.JobId, item.Outcome.ValueOrThrow()))
        );
    }

    [Theory]
    [InlineData(new[] { 0 })]
    [InlineData(new[] { 127 })]
    [InlineData(new[] { 128, 129 })]
    [InlineData(new[] { 0, 1, 127, 128, 129 })]
    public async Task A_child_the_read_leaves_out_is_read_alone_and_keeps_its_place(int[] leftOut)
    {
        var ctx = new BatchContext
        {
            LatchExecution = Execution,
            LeftOut = [.. leftOut],
            SeededChildResult = "alone",
        };

        var map = await ctx.MapAsync("m", Enumerable.Range(0, 130), n => n, Call);

        Assert.Equal(2, ctx.Reads.Count);
        Assert.Equal(leftOut.Select(n => (long)n + 1), ctx.ChildResultReads.Select(read => read.JobId));
        Assert.Equal(
            Enumerable.Range(0, 130).Select(n => (n, (long)n + 1, leftOut.Contains(n) ? "alone" : $"batch:{n + 1}")),
            map.Items.Select(item => (item.Key, item.Outcome.JobId, item.Outcome.ValueOrThrow()))
        );
    }

    [Fact]
    public async Task A_context_without_the_read_reads_every_child_alone()
    {
        var ctx = new RecordingJobContext { LatchExecution = Execution, SeededChildResult = "alone" };

        var map = await ctx.MapAsync("m", Enumerable.Range(0, 3), n => n, Call);

        Assert.Equal(new long[] { 1, 2, 3 }, ctx.ChildResultReads.Select(read => read.JobId));
        Assert.All(map.Items, item => Assert.Equal("alone", item.Outcome.ValueOrThrow()));
    }

    [Fact]
    public async Task Only_a_succeeded_child_is_asked_for_and_the_others_keep_their_outcome()
    {
        var ctx = new BatchContext(new Dictionary<string, JobStatus> { ["m/1"] = JobStatus.Failed, ["m/2"] = JobStatus.Cancelled })
        {
            LatchExecution = Execution,
        };

        var map = await ctx.MapAsync("m", Enumerable.Range(0, 4), n => n, Call);

        Assert.Equal([(1, 100), (4, 103)], Assert.Single(ctx.Reads));
        Assert.Empty(ctx.ChildResultReads);
        Assert.Equal(
            [JobStatus.Succeeded, JobStatus.Failed, JobStatus.Cancelled, JobStatus.Succeeded],
            map.Items.Select(item => item.Outcome.Status)
        );
        Assert.Equal([true, false, false, true], map.Items.Select(item => item.Outcome.HasValue));
    }

    [Fact]
    public async Task A_latch_that_names_no_execution_is_read_alone()
    {
        var ctx = new BatchContext { SeededChildResult = "alone" };

        var map = await ctx.MapAsync("m", Enumerable.Range(0, 3), n => n, Call);

        Assert.Empty(ctx.Reads);
        Assert.Equal(new long[] { 1, 2, 3 }, ctx.ChildResultReads.Select(read => read.JobId));
        Assert.All(map.Items, item => Assert.Equal("alone", item.Outcome.ValueOrThrow()));
    }

    [Fact]
    public async Task A_read_that_throws_ends_the_map_with_what_it_threw()
    {
        var ctx = new BatchContext { LatchExecution = Execution, Thrown = new OperationCanceledException("stopped") };

        var thrown = await Assert.ThrowsAsync<OperationCanceledException>(() => ctx.MapAsync("m", Enumerable.Range(0, 3), n => n, Call));

        Assert.Same(ctx.Thrown, thrown);
        Assert.Empty(ctx.ChildResultReads);
    }

    /// <summary>
    /// A recording context with the read of several results: it answers <c>batch:</c> and the job id for each execution
    /// asked, except the ones at <see cref="LeftOut"/>, counted over everything asked in order.
    /// </summary>
    private sealed class BatchContext(IReadOnlyDictionary<string, JobStatus>? seeded = null) : RecordingJobContext(seeded)
    {
        private int _asked;

        public List<(long JobId, long ExecutionNumber)[]> Reads { get; } = [];

        public HashSet<int> LeftOut { get; init; } = [];

        public Exception? Thrown { get; init; }

        private protected override Task<IReadOnlyDictionary<long, TResult>> ReadChildResultsCoreAsync<TResult>(
            IReadOnlyList<(long JobId, long ExecutionNumber)> executions,
            CancellationToken ct
        )
        {
            Reads.Add([.. executions]);
            if (Thrown is not null)
            {
                return Task.FromException<IReadOnlyDictionary<long, TResult>>(Thrown);
            }

            var results = new Dictionary<long, TResult>();
            foreach (var (jobId, _) in executions)
            {
                if (!LeftOut.Contains(_asked++))
                {
                    results[jobId] = (TResult)(object)$"batch:{jobId}";
                }
            }
            return Task.FromResult<IReadOnlyDictionary<long, TResult>>(results);
        }
    }
}
