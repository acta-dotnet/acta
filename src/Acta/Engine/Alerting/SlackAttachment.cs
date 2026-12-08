using System.Text.Json.Serialization;

namespace Acta;

/// <summary>A colored Slack attachment carrying labelled fields.</summary>
internal sealed class SlackAttachment
{
    [JsonPropertyName("color")]
    public string Color { get; init; }

    [JsonPropertyName("fields")]
    public IReadOnlyList<SlackField> Fields { get; init; }

    public SlackAttachment(string Color, IReadOnlyList<SlackField> Fields)
    {
        this.Color = Color;
        this.Fields = Fields;
    }
}
