namespace Acta;

/// <summary>
/// <see cref="IJobs.GetCheckpointValueAsync"/>: resolves the lookup, then reads one checkpoint's value by its kind and its
/// stored name. Null when no job matches, or the checkpoint does not exist or holds no value.
/// </summary>
internal sealed class GetJobCheckpointValueHandler(GetJobIdHandler getJobId, IDbSession session)
{
    public async Task<GetJobCheckpointValueResponse?> HandleAsync(GetJobCheckpointValueQuery query, CancellationToken ct) =>
        await ReadAsync(query.Job, query.Kind, query.Name, ct) is { } row ? new GetJobCheckpointValueResponse(row.Payload) : null;

    /// <summary>The checkpoint's stored value with the time of its write, or null as the public read answers it.</summary>
    internal async ValueTask<GetJobCheckpointValueRow?> ReadAsync(JobLookup job, CheckpointKind kind, string name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);

        // A name no checkpoint can be stored under matches nothing, and is never sent: a trailing space or another case
        // would match a stored name under SQL Server's comparison and not under the others'. The lookup comes first, so a
        // ref addressed to another ledger is refused whatever the name.
        if (await getJobId.HandleAsync(new GetJobIdQuery(job), ct) is not { JobId: var jobId } || !IsStorable(name))
        {
            return null;
        }

        return await session.QueryPayloadAsync(
            "GetJobCheckpointValue",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.JobId, jobId);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointKindCode, kind);
                cmd.Add(session.Dialect, ActaSchema.Checkpoint.CheckpointName, name);
            },
            DbProjectionResolver.Resolve<GetJobCheckpointValueRow>(),
            ct
        );
    }

    // What a checkpoint is stored under: 1 to 128 lowercase letters, digits, dots, hyphens, and underscores, a child's
    // sys.child name included.
    private static bool IsStorable(string name) =>
        name.Length is > 0 and <= NameSyntax.ExtendedMaxLength
        && name.All(c => c is '-' or '_' or '.' or (>= '0' and <= '9') or (>= 'a' and <= 'z'));
}

/// <summary>
/// A checkpoint's stored value with the time of the write that stored it; the read answers no row for a checkpoint that
/// holds none.
/// </summary>
[DbProjection]
internal sealed class GetJobCheckpointValueRow
{
    public readonly byte ValueFormatId;
    public readonly DateTime ModifiedAtUtc;
    public readonly byte[] Value;

    public GetJobCheckpointValueRow(byte ValueFormatId, DateTime ModifiedAtUtc, byte[] Value)
    {
        this.ValueFormatId = ValueFormatId;
        this.ModifiedAtUtc = ModifiedAtUtc;
        this.Value = Value;
    }

    public JobPayload Payload => JobPayload.Trusted(JobPayloadFormat.ForId(ValueFormatId), Value);
}
