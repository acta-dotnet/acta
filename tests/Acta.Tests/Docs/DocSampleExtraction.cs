using System.Net;
using System.Text.RegularExpressions;

namespace Acta.Tests.Docs;

/// <summary>
/// The one parser for code samples embedded in shipped prose: fenced <c>csharp</c> blocks in
/// Markdown-ish documents and <c>&lt;pre&gt;&lt;code&gt;</c> blocks in the site's HTML, with the spans that colour
/// them taken out, entities decoded and line endings normalized so a CRLF checkout compares equal to an LF one.
/// </summary>
public static partial class DocSampleExtraction
{
    /// <summary>The documents that must all carry the identical first-run program.</summary>
    public static readonly string[] FirstRunDocuments = ["site/llms.txt", "README.md", "site/start.html"];

    /// <summary>Opening line of the first-run program; the marker that identifies it in any document.</summary>
    public const string FirstRunMarker = "using Shipping;";

    /// <summary>The fence delimiter, and the language whose fences carry the samples the gates read.</summary>
    private const string Fence = "```";
    private const string FenceLanguage = "csharp";

    /// <summary>Repository root, located by walking up from the running assembly to Acta.slnx.</summary>
    public static string RepoRoot { get; } = ResolveRepoRoot();

    /// <summary>
    /// Reads a document by repo-relative path and returns its code blocks in document order.
    /// Markdown yields only <c>csharp</c>-fenced blocks; the site's HTML has no language marker on a
    /// <c>&lt;pre&gt;&lt;code&gt;</c> block, so it yields every one of them, shell commands included.
    /// Callers select the sample they mean by content, which is language-agnostic either way.
    /// </summary>
    public static IReadOnlyList<string> CodeBlocks(string relativeDocument)
    {
        var text = Read(relativeDocument);
        return relativeDocument.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? HtmlCodeBlocks(text) : CSharpFences(text);
    }

    /// <summary>A document's text by repo-relative path, line endings normalized.</summary>
    public static string Read(string relativeDocument) =>
        Normalize(File.ReadAllText(Path.Combine(RepoRoot, relativeDocument.Replace('/', Path.DirectorySeparatorChar))));

    /// <summary>
    /// The site's file listings in document order: every <c>&lt;figure class="listing"&gt;</c> whose caption names a
    /// file, with the caption's note (empty when it has none) and the decoded code. A listing with no file name, such as
    /// a terminal command, is skipped.
    /// </summary>
    public static IReadOnlyList<(string File, string Note, string Code)> FileListings(string html) =>
        [
            .. ListingRegex()
                .Matches(html)
                .Select(m =>
                    (
                        File: CaptionPart(m.Groups["caption"].Value, "file"),
                        Note: CaptionPart(m.Groups["caption"].Value, "note"),
                        Code: Shown(m.Groups["code"].Value)
                    )
                )
                .Where(listing => listing.File.Length > 0),
        ];

    /// <summary>The first-run program as the document publishes it, once for each database the reader can pick.</summary>
    public static IReadOnlyList<string> FirstRunPrograms(string relativeDocument) =>
        CodeBlocks(relativeDocument).Where(b => b.StartsWith(FirstRunMarker, StringComparison.Ordinal)).ToList();

    /// <summary>
    /// The first-run program on SQLite, which every door publishes. A document holds exactly one; zero or several means
    /// it changed shape.
    /// </summary>
    public static string FirstRunProgram(string relativeDocument)
    {
        var matches = FirstRunPrograms(relativeDocument).Where(b => b.Contains("using Acta.Sqlite;", StringComparison.Ordinal)).ToList();
        return matches.Count == 1
            ? matches[0]
            : throw new InvalidOperationException(
                $"{relativeDocument}: expected exactly one SQLite program opening with '{FirstRunMarker}', found {matches.Count}."
            );
    }

    /// <summary>Every job name declared by a <c>[Job("...")]</c> attribute in the given code.</summary>
    public static IReadOnlyList<string> JobNames(string code) => JobAttributeRegex().Matches(code).Select(m => m.Groups[1].Value).ToList();

    /// <summary>Line-ending normalization plus trailing-blank trim: what "byte-identical" means here.</summary>
    public static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');

    /// <summary>
    /// Whether a trimmed line opens a C# fence. A fence's info string is the language followed by
    /// whatever attributes the renderer understands (<c>```csharp title="Program.cs"</c>), so only its
    /// first whitespace-separated token names the language. Matching the whole line instead made an
    /// attributed fence invisible to every drift gate at once.
    /// </summary>
    public static bool OpensCSharpFence(string line) =>
        line.StartsWith(Fence, StringComparison.Ordinal)
        && line[Fence.Length..].Split(default(char[]), StringSplitOptions.RemoveEmptyEntries) is [FenceLanguage, ..];

    private static IReadOnlyList<string> CSharpFences(string text)
    {
        var blocks = new List<string>();
        var lines = text.Split('\n');
        var open = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (open < 0)
            {
                if (OpensCSharpFence(line))
                {
                    open = i + 1;
                }
                continue;
            }
            if (line == Fence)
            {
                blocks.Add(Normalize(string.Join('\n', lines[open..i])));
                open = -1;
            }
        }

        return open < 0 ? blocks : throw new InvalidOperationException("Unterminated ```csharp fence.");
    }

    private static IReadOnlyList<string> HtmlCodeBlocks(string text) =>
        PreCodeRegex().Matches(text).Select(m => Shown(m.Groups[1].Value)).ToList();

    private static string Shown(string code) => Normalize(WebUtility.HtmlDecode(SpanTagRegex().Replace(code, "")));

    private static string CaptionPart(string caption, string part) =>
        CaptionSpanRegex().Matches(caption).FirstOrDefault(m => m.Groups["part"].Value == part) is { } span
            ? WebUtility.HtmlDecode(span.Groups["text"].Value).Trim()
            : "";

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Acta.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException(
            "DocSampleExtraction could not locate Acta.slnx marking the repo root from " + AppContext.BaseDirectory
        );
    }

    [GeneratedRegex("</?span[^>]*>")]
    private static partial Regex SpanTagRegex();

    [GeneratedRegex(@"<pre><code>(.*?)</code></pre>", RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex PreCodeRegex();

    [GeneratedRegex(
        @"<figure class=""listing[^""]*"">\s*<figcaption>(?<caption>.*?)</figcaption>\s*<pre><code>(?<code>.*?)</code></pre>",
        RegexOptions.Singleline
    )]
    private static partial Regex ListingRegex();

    [GeneratedRegex(@"<span class=""(?<part>file|note)"">(?<text>.*?)</span>", RegexOptions.Singleline)]
    private static partial Regex CaptionSpanRegex();

    [GeneratedRegex(@"\[Job\(\s*""([^""]*)""", RegexOptions.Compiled)]
    private static partial Regex JobAttributeRegex();
}
