using System.Data.Common;

namespace Acta;

/// <summary>
/// <see cref="ExecutionOperations.RecordJobStepAsync(RecordJobStepCommand, CancellationToken)"/>: one routine call
/// records the outcome and answers its decision, in a transaction of its own or on a step's.
/// </summary>
internal sealed class RecordJobStepHandler(IDbSession session)
{
    private static readonly StoreCommand Record = new("RecordJobStep");

    public Task<RecordJobStepResponse> HandleAsync(RecordJobStepCommand command, CancellationToken ct) =>
        ExecutionFencedException.TranslateAsync(
            session.ExecuteOneAsync(Record, cmd => Bind(cmd, command), DbProjectionResolver.Resolve<RecordJobStepResponse>(), ct)
        );

    /// <summary>The record on <paramref name="transaction"/>, which the caller commits or rolls back.</summary>
    public Task<RecordJobStepResponse> HandleAsync(RecordJobStepCommand command, DbTransaction transaction, CancellationToken ct)
    {
        return ExecutionFencedException.TranslateAsync(OnTransactionAsync());

        async Task<RecordJobStepResponse> OnTransactionAsync() =>
            await session.ExecuteInTransactionAsync(
                transaction,
                Record,
                cmd => Bind(cmd, command),
                DbProjectionResolver.Resolve<RecordJobStepResponse>(),
                ct
            )
                is [.., var recorded]
                ? recorded
                : throw new InvalidOperationException($"{Record.Operation} returned no row; its SQL must answer exactly one.");
    }

    public Task<DbTransaction> BeginStepTransactionAsync(CancellationToken ct) => session.BeginStepTransactionAsync(ct);

    public Task CommitStepTransactionAsync(DbTransaction transaction) => session.CommitStepTransactionAsync(transaction);

    private void Bind(DbCommand cmd, RecordJobStepCommand command)
    {
        cmd.Add(session.Dialect, ActaSchema.Step.JobId, command.Fence.JobId);
        cmd.Add(session.Dialect, ActaSchema.JobState.ExecutionNumber, command.Fence.ExecutionNumber);
        cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.Fence.WorkerId);
        cmd.Add(session.Dialect, ActaSchema.Step.StepName, command.Name);
        cmd.Add(session.Dialect, ActaSchema.Sql.StepSucceeded, command.Succeeded);
        cmd.Add(session.Dialect, ActaSchema.Step.ResultFormatId, command.ResultFormatId);
        cmd.Add(session.Dialect, ActaSchema.Step.Result, command.Result);
        cmd.Add(session.Dialect, ActaSchema.Step.FailureMessage, command.FailureMessage);
        cmd.Add(session.Dialect, ActaSchema.Step.Version, command.ExpectedVersion);
        cmd.Add(session.Dialect, ActaSchema.Sql.StepResetCount, command.ResetCount);
    }
}
