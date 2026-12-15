using System.Text;
using System.Text.RegularExpressions;

namespace Acta.Emit.Features.Learn;

/// <summary>A stretch of a listing in a span of its own: its class, and the attributes the page's script reads.</summary>
internal readonly record struct Mark(int Start, int End, string Class, string Attributes = "");

/// <summary>The code of a listing in the colours of <c>site/assets/site.css</c>, by the language it is marked with.</summary>
internal static partial class ListingColour
{
    public static string Esc(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    public static string Colour(string language, string code) =>
        language switch
        {
            "csharp" => CSharpColour.Colour(code),
            "sql" => Paint(code, Named(Sql(), code)),
            "bash" => Paint(code, Named(Terminal(), code)),
            _ => Esc(code),
        };

    /// <summary>
    /// <paramref name="src"/> with a span around each mark; a mark may hold others and may not cross one. A span ends with
    /// its line and opens again on the next, so any line can be banded by itself.
    /// </summary>
    public static string Paint(string src, IEnumerable<Mark> marks)
    {
        var html = new StringBuilder();
        var open = new Stack<Mark>();
        var at = 0;

        void Write(int to)
        {
            var text = Esc(src[at..to]);
            var turn = string.Concat(open.Select(_ => "</span>")) + '\n' + string.Concat(open.Reverse().Select(Open));
            html.Append(open.Count > 0 ? text.Replace("\n", turn, StringComparison.Ordinal) : text);
            at = to;
        }

        void CloseUpTo(int position)
        {
            while (open.TryPeek(out var mark) && mark.End <= position)
            {
                Write(mark.End);
                html.Append("</span>");
                open.Pop();
            }
            Write(position);
        }

        foreach (var mark in marks.Where(mark => mark.End > mark.Start).OrderBy(mark => mark.Start).ThenByDescending(mark => mark.End))
        {
            CloseUpTo(mark.Start);
            html.Append(Open(mark));
            open.Push(mark);
        }
        CloseUpTo(src.Length);
        return html.ToString();
    }

    private static string Open(Mark mark) => $"<span class=\"{mark.Class}\"{mark.Attributes}>";

    /// <summary>A mark for each match, its class the name of the group that matched.</summary>
    private static IEnumerable<Mark> Named(Regex tokens, string code) =>
        tokens
            .Matches(code)
            .SelectMany(match => match.Groups.Values.Skip(1).Where(group => group.Success))
            .Select(group => new Mark(group.Index, group.Index + group.Length, group.Name));

    // The site writes SQL keywords in capitals and Acta's names in lower case, so a word in capitals is a keyword.
    [GeneratedRegex(@"(?<c>--[^\n]*)|(?<s>'[^']*')|(?<k>\b[A-Z]{2,}\b)|(?<n>\b\d+\b)")]
    private static partial Regex Sql();

    // The command a line opens with, its switches, its quoted arguments, and a comment.
    [GeneratedRegex(
        @"(?<c>(?<=^|\s)\#[^\n]*)|(?<s>""[^""\n]*""|'[^'\n]*')|(?<k>(?<=\s)--?[A-Za-z][\w-]*)|(?<f>^[\w./-]+)",
        RegexOptions.Multiline
    )]
    private static partial Regex Terminal();
}
