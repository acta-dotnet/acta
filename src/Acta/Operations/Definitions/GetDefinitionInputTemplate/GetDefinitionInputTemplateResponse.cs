using System.Text.Json.Serialization;

namespace Acta;

/// <summary>
/// A definition's input contract: the name of the type its handler takes, the format its input is stored in, and, for a JSON input,
/// a template the enqueue form can start its editor from. The template comes from the deployed code and shows the input's shape; it
/// is no contract and no default value.
/// </summary>
public sealed class GetDefinitionInputTemplateResponse
{
    /// <summary>The definition's namespace.</summary>
    public string JobNamespace { get; init; }

    /// <summary>The definition's name within its namespace.</summary>
    public string JobName { get; init; }

    /// <summary>The full name of the type the definition's handler takes as input, as its code spells it.</summary>
    public string InputTypeName { get; init; }

    /// <summary>The input's payload format; the JSON omits it.</summary>
    [JsonIgnore]
    public JobPayloadFormat InputFormat { get; init; }

    /// <summary>A JSON template of the input to start from; null when the input has no JSON form.</summary>
    public string? TemplateJson { get; init; }

    public GetDefinitionInputTemplateResponse(
        string JobNamespace,
        string JobName,
        string InputTypeName,
        JobPayloadFormat InputFormat,
        string? TemplateJson
    )
    {
        this.JobNamespace = JobNamespace;
        this.JobName = JobName;
        this.InputTypeName = InputTypeName;
        this.InputFormat = InputFormat;
        this.TemplateJson = TemplateJson;
    }

    /// <summary>The name of <see cref="InputFormat"/>, such as <c>json</c>, which is how the wire names a format.</summary>
    public string InputFormatName => InputFormat.Name;
}
