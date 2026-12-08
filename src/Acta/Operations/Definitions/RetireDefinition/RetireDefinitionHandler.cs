using Microsoft.Extensions.Options;

namespace Acta;

/// <summary>
/// <see cref="IDefinitions.RetireAsync"/>: resolves the natural key and retires the definition, its permanent job and its
/// schedules in one transaction, version-guarded, then cancels its parked jobs in passes of at most
/// <see cref="JobsOptions.RetirePassSize"/>, each its own transaction, until a pass reads to the end. Every retire that answers Applied runs the passes, so retiring a retired definition again
/// finishes passes a crash cut short. Descendants of a cancelled job are left alone, because a child of a job of the
/// retired definition usually belongs to a definition the operator did not retire.
/// </summary>
internal sealed class RetireDefinitionHandler(
    GetDefinitionIdHandler getDefinitionId,
    IDbSession session,
    CancelDefinitionJobsHandler cancelDefinitionJobs,
    IOptions<JobsOptions> options
)
{
    public async Task<RetireDefinitionResponse> HandleAsync(RetireDefinitionCommand command, CancellationToken ct)
    {
        if (
            await getDefinitionId.HandleAsync(new GetDefinitionIdQuery(command.JobNamespace, command.JobName), ct)
            is not { DefinitionId: var definitionId }
        )
        {
            return new RetireDefinitionResponse(ControlAction.NotFound, null);
        }

        var row = await FlipAsync(definitionId, command, ct);
        var response = new RetireDefinitionResponse(row.Action.ToControlAction(), row.Version);
        if (response.Action == ControlAction.Applied)
        {
            // The passes do not take the caller's token: a caller that stops waiting, as a closed dashboard tab does,
            // leaves them running to the end.
            await DrainAsync(definitionId, row.NamespaceId!.Value, command).WaitAsync(ct);
        }

        return response;
    }

    /// <summary>The retire's first transaction alone: the definition, its permanent job and its schedules.</summary>
    internal Task<RetireDefinitionRow> FlipAsync(int definitionId, RetireDefinitionCommand command, CancellationToken ct) =>
        session.ExecuteOneAsync(
            new StoreCommand("RetireDefinition"),
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Definition.DefinitionId, definitionId);
                cmd.Add(session.Dialect, ActaSchema.Definition.Version, command.ExpectedVersion);
                cmd.AddOperatorAudit(session.Dialect, command.Actor, command.ReasonMessage);
            },
            DbProjectionResolver.Resolve<RetireDefinitionRow>(),
            ct
        );

    private async Task DrainAsync(int definitionId, int namespaceId, RetireDefinitionCommand command)
    {
        for (long? after = 0; after is { } from; )
        {
            after = (
                await cancelDefinitionJobs.HandleAsync(
                    new CancelDefinitionJobsCommand(
                        definitionId,
                        namespaceId,
                        from,
                        options.Value.RetirePassSize,
                        command.ReasonMessage,
                        command.Actor
                    ),
                    CancellationToken.None
                )
            ).NextAfterJobId;
        }
    }
}

/// <summary>The retire's first transaction's one row: the action, the definition's version after it, and its namespace id.</summary>
[DbProjection(ByName = true)]
internal sealed class RetireDefinitionRow
{
    public readonly DefinitionOverrideAction Action;
    public readonly long? Version;
    public readonly int? NamespaceId;

    public RetireDefinitionRow(DefinitionOverrideAction Action, long? Version, int? NamespaceId)
    {
        this.Action = Action;
        this.Version = Version;
        this.NamespaceId = NamespaceId;
    }
}
