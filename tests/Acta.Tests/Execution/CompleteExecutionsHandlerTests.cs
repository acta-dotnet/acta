using Acta.Tests.Runtime;
using Xunit;

namespace Acta.Tests.Execution;

/// <summary>
/// A plain batch's answers. PostgreSQL's and SQL Server's plain path answers only the completions it did not land, so
/// the handler reads every other one as landed the way it asked; the finalizer settles each job on its answer.
/// </summary>
public sealed class CompleteExecutionsHandlerTests
{
    [Fact(DisplayName = "A plain batch answered in part reads each unanswered completion as landed the way it asked")]
    public async Task A_plain_batch_answered_in_part_reads_the_rest_as_landed()
    {
        var missed = new CompleteExecutionsRow(
            2,
            7,
            CompleteExecutionsAction.NotOwner,
            (byte)JobStatusCode.Cancelled,
            null,
            new DateTime(2026, 7, 4, 12, 0, 0, DateTimeKind.Utc),
            ParentReleased: true,
            LanePromoted: true
        );
        var session = new ScriptedSession(call =>
            call.Stem == "CompleteExecutions" ? new List<CompleteExecutionsRow> { missed } : throw new NotSupportedException(call.Stem)
        );

        // The unanswered ones share a job id or an execution number with the answered one, never both.
        var response = await new CompleteExecutionsHandler(session).HandleAsync(
            new CompleteExecutionsCommand(1, [Plain(1, 3, true), Plain(2, 7, false), Plain(2, 8, false), Plain(3, 7, true)]),
            TestContext.Current.CancellationToken
        );

        Assert.Same(missed, response.Rows[1]);
        Assert.Equal(
            [
                (1L, 3L, CompleteExecutionsAction.Completed, JobStatusCode.Succeeded, false, false),
                (2L, 7L, CompleteExecutionsAction.NotOwner, JobStatusCode.Cancelled, true, true),
                (2L, 8L, CompleteExecutionsAction.Completed, JobStatusCode.Failed, false, false),
                (3L, 7L, CompleteExecutionsAction.Completed, JobStatusCode.Succeeded, false, false),
            ],
            response.Rows.Select(r =>
                (r.JobId, r.ExecutionNumber, r.Action, (JobStatusCode)r.FinalJobStatusCode!.Value, r.ParentReleased, r.LanePromoted)
            )
        );
    }

    private static CompleteExecutionsValues Plain(long jobId, long executionNumber, bool succeeded) =>
        new(
            jobId,
            executionNumber,
            succeeded,
            ResultFormatId: 0,
            Result: default,
            succeeded ? EventCode.JobExecutionSucceeded : EventCode.JobFailed,
            Reason: null,
            EventMessage: null,
            DurationMs: 5,
            WaitMs: 1,
            FailureCount: null,
            RetentionSeconds: null
        );
}
