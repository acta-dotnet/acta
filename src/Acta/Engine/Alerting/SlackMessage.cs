using System.Text.Json.Serialization;

namespace Acta;

/// <summary>Top-level Slack webhook payload.</summary>
internal sealed class SlackMessage
{
    [JsonPropertyName("text")]
    public string Text { get; init; }

    [JsonPropertyName("attachments")]
    public IReadOnlyList<SlackAttachment> Attachments { get; init; }

    public SlackMessage(string Text, IReadOnlyList<SlackAttachment> Attachments)
    {
        this.Text = Text;
        this.Attachments = Attachments;
    }
}
