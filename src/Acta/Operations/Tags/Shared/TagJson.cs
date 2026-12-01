namespace Acta;

internal static class TagJson
{
    public static string Write(IReadOnlyList<TagInput> tags) => JsonRows.Array(tags, static (writer, tag, _) =>
        {
            writer.WriteString("tag_name", tag.Name);
            JsonRows.Text(writer, "tag_value", tag.Value);
            JsonRows.Text(writer, "tag_value_search", TagValueSearch.Normalize(tag.Value));
        });
}
