using System.Text.Json.Serialization;

namespace Acta;

/// <summary>One Slack attachment field; <c>Short</c> renders two-per-row.</summary>
internal sealed class SlackField
{
    [JsonPropertyName("title")]
    public string Title { get; init; }

    [JsonPropertyName("value")]
    public string Value { get; init; }

    [JsonPropertyName("short")]
    public bool Short { get; init; }

    public SlackField(string Title, string Value, bool Short)
    {
        this.Title = Title;
        this.Value = Value;
        this.Short = Short;
    }
}
