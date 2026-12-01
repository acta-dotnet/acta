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

        void Bind(DbCommand cmd) =>
            cmd.Parameters.Add(session.Dialect.CreateParameter(ActaSchema.Definition.NamespaceId, query.NamespaceId));
        StoredDefinitionContract Map(DbDataReader reader) => read(reader).ToContract();
    }
}

/// <summary>
/// Flat database row for a stored definition; maps into the nested contract/policy shape after binding.
/// </summary>
[DbProjection(ByName = true)]
internal sealed record ListDefinitionContractsRow(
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
