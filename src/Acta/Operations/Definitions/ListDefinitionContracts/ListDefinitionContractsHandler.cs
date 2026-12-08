using System.Data.Common;

namespace Acta;

/// <summary><see cref="DefinitionsOperations.ListDefinitionContractsAsync(int, CancellationToken)"/>: one read.</summary>
internal sealed class ListDefinitionContractsHandler(IDbSession session)
{
    public async Task<ListDefinitionContractsResponse> HandleAsync(ListDefinitionContractsQuery query, CancellationToken ct)
    {
        var read = DbProjectionResolver.Resolve<ListDefinitionContractsRow>();
        // Inside a deploy's transaction the read sees the rows that deploy has written.
        var contracts = query.Transaction is { } transaction
            ? await session.ExecuteInTransactionAsync(transaction, new StoreCommand("ListDefinitionContracts"), Bind, Map, ct)
            : await session.QueryListAsync("ListDefinitionContracts", Bind, Map, ct);
        return new ListDefinitionContractsResponse(contracts);

        void Bind(DbCommand cmd) => cmd.Add(session.Dialect, ActaSchema.Definition.NamespaceId, query.NamespaceId);
        StoredDefinitionContract Map(DbDataReader reader) => read(reader).ToContract();
    }
}

/// <summary>
/// Flat database row for a stored definition; maps into the nested contract/policy shape after binding.
/// </summary>
[DbProjection(ByName = true)]
internal sealed class ListDefinitionContractsRow
{
    public readonly string DefinitionName;
    public readonly string InputTypeName;
    public readonly string? ResultTypeName;
    public readonly byte InputFormatId;
    public readonly string InputFormatName;
    public readonly byte ResultFormatId;
    public readonly string ResultFormatName;
    public readonly int DefinitionId;
    public readonly string DefinitionHash;
    public readonly DefinitionStatusCode Status;
    public readonly JobPriorityCode Priority;
    public readonly int MaxAttempts;
    public readonly int? ConcurrencyLimit;
    public readonly string? RateLimit;
    public readonly string? RateName;
    public readonly string Backoff;
    public readonly int ExecutionTimeoutSeconds;
    public readonly int DeadlineSeconds;
    public readonly DeadlineBehaviorCode DeadlineBehavior;
    public readonly int JobRetentionSeconds;
    public readonly EventRecordingCode EventRecording;
    public readonly AlertProfileCode AlertProfile;
    public readonly FiringFailurePolicyCode FiringFailurePolicy;
    public readonly ScheduledDeliveryCode ScheduledDelivery;
    public readonly string? AlertChannelName;
    public readonly string? RunbookUrl;

    public ListDefinitionContractsRow(
        string DefinitionName,
        string InputTypeName,
        string? ResultTypeName,
        byte InputFormatId,
        string InputFormatName,
        byte ResultFormatId,
        string ResultFormatName,
        int DefinitionId,
        string DefinitionHash,
        DefinitionStatusCode Status,
        JobPriorityCode Priority,
        int MaxAttempts,
        int? ConcurrencyLimit,
        string? RateLimit,
        string? RateName,
        string Backoff,
        int ExecutionTimeoutSeconds,
        int DeadlineSeconds,
        DeadlineBehaviorCode DeadlineBehavior,
        int JobRetentionSeconds,
        EventRecordingCode EventRecording,
        AlertProfileCode AlertProfile,
        FiringFailurePolicyCode FiringFailurePolicy,
        ScheduledDeliveryCode ScheduledDelivery,
        string? AlertChannelName,
        string? RunbookUrl
    )
    {
        this.DefinitionName = DefinitionName;
        this.InputTypeName = InputTypeName;
        this.ResultTypeName = ResultTypeName;
        this.InputFormatId = InputFormatId;
        this.InputFormatName = InputFormatName;
        this.ResultFormatId = ResultFormatId;
        this.ResultFormatName = ResultFormatName;
        this.DefinitionId = DefinitionId;
        this.DefinitionHash = DefinitionHash;
        this.Status = Status;
        this.Priority = Priority;
        this.MaxAttempts = MaxAttempts;
        this.ConcurrencyLimit = ConcurrencyLimit;
        this.RateLimit = RateLimit;
        this.RateName = RateName;
        this.Backoff = Backoff;
        this.ExecutionTimeoutSeconds = ExecutionTimeoutSeconds;
        this.DeadlineSeconds = DeadlineSeconds;
        this.DeadlineBehavior = DeadlineBehavior;
        this.JobRetentionSeconds = JobRetentionSeconds;
        this.EventRecording = EventRecording;
        this.AlertProfile = AlertProfile;
        this.FiringFailurePolicy = FiringFailurePolicy;
        this.ScheduledDelivery = ScheduledDelivery;
        this.AlertChannelName = AlertChannelName;
        this.RunbookUrl = RunbookUrl;
    }

    public StoredDefinitionContract ToContract() =>
        new(
            DefinitionName,
            new DefinitionContract(InputTypeName, ResultTypeName, InputFormatId, InputFormatName, ResultFormatId, ResultFormatName),
            DefinitionId,
            DefinitionHash,
            Status,
            new EffectiveJobPolicy(
                Priority,
                MaxAttempts,
                ConcurrencyLimit,
                RateLimit,
                RateName,
                Backoff,
                ExecutionTimeoutSeconds,
                DeadlineSeconds,
                DeadlineBehavior,
                JobRetentionSeconds,
                EventRecording,
                AlertProfile,
                FiringFailurePolicy,
                ScheduledDelivery,
                AlertChannelName,
                RunbookUrl
            )
        );
}
