namespace Acta;

/// <summary><see cref="ExecutionOperations.CompleteExecutionsAsync"/>: one routine call writes the whole batch.</summary>
internal sealed class CompleteExecutionsHandler(IDbSession session)
{
    public async Task<CompleteExecutionsResponse> HandleAsync(CompleteExecutionsCommand command, CancellationToken ct)
    {
        var rows = await session.ExecuteAsync(
            new StoreCommand("CompleteExecutions"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.JobState.LeasedByWorkerId, command.WorkerId);
                session.Dialect.BindCompleteExecutions(cmd, command, session.Schema);
            },
            DbProjectionResolver.Resolve<CompleteExecutionsRow>(),
            ct
        );
        return new(command.IsPlain && rows.Count < command.Completions.Count ? WithLanded(command.Completions, rows) : rows);
    }

    /// <summary>
    /// A plain batch's answers: its routine answers only the completions it did not land, SQLite's all of them, and each
    /// other one landed Succeeded or Failed as it asked, with no next run, so no database instant to compare, and no wake.
    /// </summary>
    private static CompleteExecutionsRow[] WithLanded(
        IReadOnlyList<CompleteExecutionsValues> completions,
        IReadOnlyList<CompleteExecutionsRow> missed
    )
    {
        var answers = new CompleteExecutionsRow[completions.Count];
        for (var i = 0; i < completions.Count; i++)
        {
            var c = completions[i];
            answers[i] = Find(missed, c)
                ?? new CompleteExecutionsRow(
                    c.JobId,
                    c.ExecutionNumber,
                    CompleteExecutionsAction.Completed,
                    (byte)(c.Succeeded ? JobStatusCode.Succeeded : JobStatusCode.Failed),
                    FinalNextRunAtUtc: null,
                    DbNowUtc: default,
                    ParentReleased: false,
                    LanePromoted: false
                );
        }
        return answers;
    }

    private static CompleteExecutionsRow? Find(IReadOnlyList<CompleteExecutionsRow> rows, CompleteExecutionsValues completion)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].JobId == completion.JobId && rows[i].ExecutionNumber == completion.ExecutionNumber)
            {
                return rows[i];
            }
        }
        return null;
    }
}
