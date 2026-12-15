namespace Acta;

/// <summary>
/// Finds the row a tag target names. A tenant or namespace target carries its name; a definition or job target
/// names its entity the way operators do - a natural key or a ref - and resolves through the owning group's read.
/// An entity that does not exist resolves to null, which the tag operations report as NotFound.
/// </summary>
internal sealed class GetTagTargetHandler(GetJobIdHandler getJobId, GetDefinitionIdHandler getDefinitionId)
{
    public ValueTask<GetTagTargetResponse?> HandleAsync(GetTagTargetQuery query, CancellationToken ct) => ResolveAsync(query.Target, ct);

    private async ValueTask<GetTagTargetResponse?> ResolveAsync(TagTarget target, CancellationToken ct)
    {
        switch (target.EntityCode)
        {
            case EntityKind.Tenant:
            case EntityKind.Namespace:
                return new GetTagTargetResponse(target.EntityCode, null, (string)target.Lookup);

            case EntityKind.Definition:
            {
                var (jobNamespace, jobName) = ((string, string))target.Lookup;
                var definition = await getDefinitionId.HandleAsync(new GetDefinitionIdQuery(jobNamespace, jobName), ct);
                return definition is null ? null : new GetTagTargetResponse(EntityKind.Definition, definition.DefinitionId, null);
            }

            case EntityKind.Job:
            {
                var job = await getJobId.HandleAsync(new GetJobIdQuery((JobLookup)target.Lookup), ct);
                return job is null ? null : new GetTagTargetResponse(EntityKind.Job, job.JobId, null);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(target), target.EntityCode, "Unsupported tag target entity.");
        }
    }
}
