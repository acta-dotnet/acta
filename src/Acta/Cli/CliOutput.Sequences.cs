namespace Acta;

internal static partial class CliOutput
{
    public static void WriteSequenceList(TextWriter writer, ListSequencesResponse page, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                WriteArray(w, "items", page.Items, item =>
                {
                    w.WriteString("name", item.Name);
                    w.WriteNumber("current", item.Current);
                });
                w.WriteBoolean("hasMore", page.HasMore);
                WriteJsonStringOrNull(w, "nextCursor", page.NextCursor);
            });
            return;
        }

        if (page.Items.Count == 0)
        {
            writer.WriteLine("(no sequences)");
            return;
        }

        foreach (var item in page.Items)
        {
            writer.WriteLine($"{item.Name}  {item.Current}");
        }

        if (page.HasMore && page.NextCursor is { } cursor)
        {
            writer.WriteLine($"next-cursor: {cursor}");
        }
    }

    /// <summary>Writes a sequence and the number it stands at, which a read and a floor both answer.</summary>
    public static void WriteSequence(TextWriter writer, string name, long current, bool json)
    {
        if (json)
        {
            WriteJson(writer, w =>
            {
                w.WriteString("name", name);
                w.WriteNumber("current", current);
            });
            return;
        }

        writer.WriteLine($"sequence: {name}");
        writer.WriteLine($"current: {current}");
    }
}
