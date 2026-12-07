using Xunit;

namespace Acta.Tests.Context;

/// <summary>A map's replay over a context that reads its children: it starts and builds only the children it has not started.</summary>
public sealed class ChildGroupReplayTests
{
    [Fact]
    public async Task A_replayed_map_starts_and_builds_only_the_children_it_has_not_started()
    {
        var ctx = new ReadingContext();
        ctx.Existing["grp/1"] = new EnqueueJobResponse(101, JobRef.New(), EnqueueJobAction.Deduplicated);
        ctx.Existing["grp/3"] = new EnqueueJobResponse(103, JobRef.New(), EnqueueJobAction.Deduplicated);
        var built = new List<int>();

        var outcome = await ctx.MapAsync(
            "grp",
            (int[])[1, 2, 3],
            i => i,
            i =>
            {
                built.Add(i);
                return new { };
            }
        );

        Assert.Equal([2], built);
        Assert.Equal(["children:grp/1,grp/2,grp/3", "start:grp/2", "wait:101", "wait:grp/2", "wait:103"], ctx.Events);
        Assert.Equal([101, 1, 103], outcome.Items.Select(item => item.Outcome.JobId));
        Assert.True(outcome.Succeeded);
    }

    [Fact]
    public async Task A_replayed_map_batches_only_missing_children_in_order()
    {
        var ctx = new BatchReadingContext();
        ctx.Existing["grp/2"] = new EnqueueJobResponse(102, JobRef.New(), EnqueueJobAction.Deduplicated);
        var built = new List<int>();

        var outcome = await ctx.MapAsync(
            "grp",
            (int[])[1, 2, 3, 4],
            i => i,
            i =>
            {
                built.Add(i);
                return new { Value = i };
            }
        );

        Assert.Equal([1, 3, 4], built);
        Assert.Single(ctx.BatchCalls);
        Assert.Equal(["grp/1", "grp/3", "grp/4"], ctx.BatchCalls[0]);
        Assert.Equal(
            ["children:grp/1,grp/2,grp/3,grp/4", "batch:grp/1,grp/3,grp/4", "wait:grp/1", "wait:102", "wait:grp/3", "wait:grp/4"],
            ctx.Events
        );
        Assert.Equal([1, 102, 2, 3], outcome.Items.Select(item => item.Outcome.JobId));
        Assert.True(outcome.Succeeded);
    }

    /// <summary>
    /// A recording context with the map's read: the seeded children answer by name, and a wait on one answers that it
    /// landed Succeeded.
    /// </summary>
    private class ReadingContext : RecordingJobContext
    {
        public Dictionary<string, EnqueueJobResponse> Existing { get; } = new(StringComparer.Ordinal);

        private protected override Task<IReadOnlyDictionary<string, EnqueueJobResponse>?> ListChildJobsByNameCoreAsync(
            IReadOnlyList<string> names,
            CancellationToken ct
        )
        {
            Events.Add($"children:{string.Join(',', names)}");
            return Task.FromResult<IReadOnlyDictionary<string, EnqueueJobResponse>?>(
                names.Where(Existing.ContainsKey).ToDictionary(name => name, name => Existing[name], StringComparer.Ordinal)
            );
        }

        private protected override Task<SignalCheckpointState> WaitSignalCoreAsync(string name, CancellationToken ct)
        {
            if (Existing.Values.FirstOrDefault(child => RaiseChildLatch.Name(child.JobRef.Value) == name) is not { } existing)
            {
                return base.WaitSignalCoreAsync(name, ct);
            }

            Events.Add($"wait:{existing.JobId}");
            return Task.FromResult(new SignalCheckpointState(0, ChildOutcomeEnvelope.Write(JobStatusCode.Succeeded, 1)));
        }
    }

    private sealed class BatchReadingContext : ReadingContext
    {
        public List<string[]> BatchCalls { get; } = [];

        private protected override async Task<IReadOnlyList<EnqueueJobResponse>> EnqueueChildBatchCoreAsync<TInput>(
            IReadOnlyList<(TInput Input, JobEnqueueOptions Options)> children,
            CancellationToken ct
        )
        {
            var names = children.Select(c => c.Options.IdempotencyKey!).ToArray();
            BatchCalls.Add(names);
            Events.Add($"batch:{string.Join(',', names)}");
            var responses = new EnqueueJobResponse[children.Count];
            for (var i = 0; i < children.Count; i++)
            {
                responses[i] = await EnqueueChildCoreAsync(children[i].Input, children[i].Options, ct);
                Events.RemoveAt(Events.Count - 1);
            }
            return responses;
        }
    }
}
