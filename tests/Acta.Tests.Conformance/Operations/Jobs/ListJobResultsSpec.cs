using System.Text;
using Acta.Tests.Conformance.Contracts;
using Acta.Tests.Conformance.Testing;
using Microsoft.Extensions.DependencyInjection;
using TestJobs;
using Xunit;

namespace Acta.Tests.Conformance.Operations.Jobs;

/// <summary>
/// Conformance for the read of several results at once, which a typed map makes in place of a read for each child. It
/// answers what the single read answers for the same job and execution, and leaves out what it does not carry, so the
/// single read stays the answer for every execution that is absent.
/// </summary>
[ConformanceSpec(
    "list-job-results.executions",
    "ListJobResults answers what each named execution stored, up to its size limit",
    Area = "Results",
    Contract = "ListJobResults answers the result each given execution stored and leaves out one the job has left, one with no result or one over the limit, and one of no job."
)]
[Deploys("add-numbers")]
public sealed class ListJobResultsSpec : ActaRuntimeTestBase<ConformanceFixture, JobsOf<ListJobResultsSpec>>
{
    private const int Limit = 32 * 1024;

    private ExecutionOperations Execution => Services.GetRequiredService<ExecutionOperations>();

    private JobsOperations Operations => Services.GetRequiredService<JobsOperations>();

    [Fact(
        DisplayName = "Each execution answers the bytes it stored, empty ones too, whatever the order asked, and one with no result, a result over 32 KiB, another execution number or no job is absent"
    )]
    public async Task Each_execution_answers_what_it_stored_and_the_rest_are_absent()
    {
        var ct = TestContext.Current.CancellationToken;
        var small = await SucceedAsync(await EnqueueAsync(ct), Sized('s', 5), ct);
        var atLimit = await SucceedAsync(await EnqueueAsync(ct), Sized('l', Limit), ct);
        var over = await SucceedAsync(await EnqueueAsync(ct), Sized('o', Limit + 1), ct);
        var none = await SucceedAsync(await EnqueueAsync(ct), JobPayload.None, ct);
        var empty = await SucceedAsync(await EnqueueAsync(ct), JobPayload.Bytes([]), ct);
        // A job that stored a result under each of two executions holds the later one alone.
        var ranAgain = await EnqueueAsync(ct);
        var first = await SucceedAsync(ranAgain, Sized('f', 5), ct);
        Assert.Equal(ControlAction.Applied, (await Jobs.RestartAsync(JobLookup.ById(ranAgain), ct: ct)).Action);
        var second = await SucceedAsync(ranAgain, Sized('n', 6), ct);
        Assert.Equal(first.ExecutionNumber + 1, second.ExecutionNumber);

        var results = (
            await Services
                .GetRequiredService<ListJobResultsHandler>()
                .HandleAsync(
                    new ListJobResultsQuery([
                        over,
                        (long.MaxValue, 1),
                        atLimit,
                        none,
                        first,
                        (small.JobId, small.ExecutionNumber + 1),
                        second,
                        empty,
                        small,
                    ]),
                    ct
                )
        ).Results;

        Assert.Equal(
            new Dictionary<long, (byte, string)>
            {
                [small.JobId] = Stored(Sized('s', 5)),
                [atLimit.JobId] = Stored(Sized('l', Limit)),
                [second.JobId] = Stored(Sized('n', 6)),
                [empty.JobId] = Stored(JobPayload.Bytes([])),
            },
            results.ToDictionary(result => result.JobId, result => (result.FormatId, Convert.ToBase64String(result.Data.Span)))
        );
        Assert.All(results, result => Assert.Equal((TestNamespace, "add-numbers"), (result.JobNamespace, result.JobName)));
    }

    [Fact(
        DisplayName = "A typed read of several results answers what the single typed read answers, and refuses another result type as it does"
    )]
    public async Task The_typed_read_answers_and_refuses_as_the_single_read_does()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await Jobs.EnqueueAsync(new AddNumbers(2, 3), ct: ct);
        var second = await Jobs.EnqueueAsync(new AddNumbers(4, 5), ct: ct);
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(first, ct));
        Assert.Equal(RunOnceStatus.Succeeded, await Runtime.RunOnceAsync(second, ct));
        (long JobId, long ExecutionNumber)[] executions =
        [
            (first.JobId, (await ReadJobAsync(first.JobId, ct)).ExecutionNumber),
            (second.JobId, (await ReadJobAsync(second.JobId, ct)).ExecutionNumber),
        ];

        var results = await Operations.ListJobResultsAsync<AddNumbersResult>(executions, ct);

        Assert.Equal(
            new Dictionary<long, AddNumbersResult>
            {
                [first.JobId] = await Jobs.GetResultAsync<AddNumbersResult>(first, ct),
                [second.JobId] = await Jobs.GetResultAsync<AddNumbersResult>(second, ct),
            },
            results
        );
        var single = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Jobs.TryGetResultAsync<string>(first, ct));
        var several = await Assert.ThrowsAsync<InvalidOperationException>(() => Operations.ListJobResultsAsync<string>(executions, ct));
        Assert.Contains("add-numbers", single.Message, StringComparison.Ordinal);
        Assert.Equal(single.Message, several.Message);
    }

    /// <summary>
    /// A JSON string of exactly <paramref name="bytes"/> bytes that starts with <paramref name="fill"/>. Its other
    /// characters take two bytes each, so a limit counted in characters would let a result over the limit through.
    /// </summary>
    private static JobPayload Sized(char fill, int bytes)
    {
        var wide = new string('\u00e9', (bytes - 3) / 2);
        var narrow = new string(fill, bytes - 2 - (2 * wide.Length));
        return JobPayload.CopyBytes(JobPayloadFormat.Json, Encoding.UTF8.GetBytes($"\"{narrow}{wide}\""));
    }

    private static (byte FormatId, string Data) Stored(JobPayload payload) =>
        (payload.Format.Id, Convert.ToBase64String(payload.Data.Span));

    private async Task<long> EnqueueAsync(CancellationToken ct) =>
        (await Jobs.EnqueueAsync(new EnqueueJobRequest(TestNamespace, "add-numbers", JobPayload.Json(new AddNumbers(2, 3))), ct)).JobId;

    /// <summary>
    /// Lands the job Succeeded with <paramref name="result"/>, as the worker's finalizer lands one, and
    /// answers the execution that stored it.
    /// </summary>
    private async Task<(long JobId, long ExecutionNumber)> SucceedAsync(long jobId, JobPayload result, CancellationToken ct)
    {
        var namespaceId = Runtime.RegisteredNamespaceIds[TestNamespace];
        var workerId = await ChaosSpecHelpers.WorkerIdAsync(Db, namespaceId, ct);
        var claimed = Assert.Single(await Execution.ClaimJobAsync(namespaceId, workerId, ClaimedAttempt.LeaseTtlSeconds, jobId, ct));
        var landed = await Execution.CompleteAsync(
            workerId,
            CompletionTestOps.Landing(claimed) with
            {
                ResultFormatId = result.Format.Id,
                Result = result.Data,
            },
            ct
        );
        Assert.Equal(CompleteExecutionsAction.Completed, landed.Action);
        return (claimed.JobId, claimed.ExecutionNumber);
    }
}
