namespace Acta;

/// <summary>
/// <see cref="IDefinitions.GetInputTemplateAsync"/>: one point read of the definition's stored input contract and template,
/// which a deploy wrote from the job's descriptor, so a host without the job's code answers it too.
/// </summary>
internal sealed class GetDefinitionInputTemplateHandler(IDbSession session)
{
    public async Task<GetDefinitionInputTemplateResponse?> HandleAsync(GetDefinitionInputTemplateQuery query, CancellationToken ct)
    {
        var jobNamespace = QueryValidation.ValidateNamespace(query.JobNamespace, "jobNamespace");
        var jobName = QueryValidation.ValidateJobName(query.JobName, jobNamespace, "jobName");
        if (jobNamespace is null || jobName is null)
        {
            throw new InvalidQueryException("jobNamespace and jobName are both required.");
        }

        var row = await session.QuerySingleAsync(
            "GetDefinitionInputTemplate",
            cmd =>
            {
                cmd.Add(session.Dialect, ActaSchema.Namespace.NamespaceName, jobNamespace);
                cmd.Add(session.Dialect, ActaSchema.Definition.DefinitionName, jobName);
            },
            DbProjectionResolver.Resolve<GetDefinitionInputTemplateRow>(),
            ct
        );

        return row is null
            ? null
            : new GetDefinitionInputTemplateResponse(jobNamespace, jobName, row.InputTypeName, row.InputFormat, row.InputTemplateJson);
    }
}

/// <summary>The definition's stored input contract and template.</summary>
[DbProjection]
internal sealed class GetDefinitionInputTemplateRow
{
    public readonly string InputTypeName;
    public readonly byte InputFormatId;
    public readonly string InputFormatName;
    public readonly string? InputTemplateJson;

    public GetDefinitionInputTemplateRow(string InputTypeName, byte InputFormatId, string InputFormatName, string? InputTemplateJson)
    {
        this.InputTypeName = InputTypeName;
        this.InputFormatId = InputFormatId;
        this.InputFormatName = InputFormatName;
        this.InputTemplateJson = InputTemplateJson;
    }

    /// <summary>The stored format as the descriptor declared it: a custom format keeps its stored name.</summary>
    public JobPayloadFormat InputFormat =>
        InputFormatId >= 128 ? JobPayloadFormat.Custom(InputFormatId, InputFormatName) : JobPayloadFormat.ForId(InputFormatId);
}
