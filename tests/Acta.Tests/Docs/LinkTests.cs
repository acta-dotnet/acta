using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Acta.Emit.Features.Learn;
using Xunit;

namespace Acta.Tests.Docs;

/// <summary>
/// A link the repository writes to itself leads somewhere: to a page and an id of the site, to a file and a heading of
/// the documents, to a path git holds on the main branch. The site is its hand-written files and the pages the how-tos
/// emit, which git does not hold, so a renamed heading, a moved file or a removed page fails here.
/// </summary>
public sealed partial class LinkTests
{
    private static readonly string Root = DocSampleExtraction.RepoRoot;

    /// <summary>The folders whose Markdown is read at every depth; a project under <c>src/</c> gives the files at its root.</summary>
    private static readonly string[] GuideFolders = ["docs", "tools", "demos"];

    /// <summary>The how-to section as it would be written, by repo-relative path.</summary>
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Emitted = new(() => LearnEmitter.Emit(Root));

    /// <summary>Every file of the site by served path. An emitted page carries its text; a null text is read from disk.</summary>
    private static readonly Lazy<IReadOnlyDictionary<string, string?>> Site = new(LoadSite);

    private static readonly ConcurrentDictionary<string, HashSet<string>> PageIds = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, HashSet<string>> DocumentAnchors = new(StringComparer.Ordinal);

    [Fact]
    public void A_link_on_a_site_page_leads_to_a_page_and_an_id_the_site_holds()
    {
        var dead = new List<string>();
        foreach (var page in SitePages())
        {
            var folder = page[..(page.LastIndexOf('/') + 1)];
            foreach (var link in Attribute().Matches(SiteText(page)).Select(match => match.Groups[1].Value))
            {
                if (Scheme().IsMatch(link))
                {
                    continue;
                }
                var target = link[0] switch
                {
                    '#' => page + link,
                    '/' => link,
                    _ => folder + link,
                };
                if (DeadOnSite(target) is { } reason)
                {
                    dead.Add($"site{page}: {link} ({reason})");
                }
            }
        }

        Assert.True(dead.Count == 0, "Dead links on the site's pages:\n" + string.Join("\n", dead));
    }

    [Fact]
    public void A_link_to_the_site_by_its_domain_leads_to_a_page_and_an_id_the_site_holds()
    {
        var dead = new List<string>();
        foreach (var (source, text) in SiteTexts().Concat(Documents()))
        {
            foreach (var link in DomainLink().Matches(text).Select(match => match.Groups[1].Value.TrimEnd('.', ',', ';', ':', '*')))
            {
                if (DeadOnSite(link) is { } reason)
                {
                    dead.Add($"{source}: https://useacta.net{link} ({reason})");
                }
            }
        }

        Assert.True(dead.Count == 0, "Dead links to useacta.net:\n" + string.Join("\n", dead));
    }

    [Fact]
    public void A_link_in_a_document_leads_to_a_file_and_a_heading_that_exist()
    {
        var dead = new List<string>();
        foreach (var (source, text) in Documents())
        {
            var folder = source[..(source.LastIndexOf('/') + 1)];
            foreach (var link in MarkdownLink().Matches(Prose(text)).Select(match => match.Groups[1].Value))
            {
                if (Scheme().IsMatch(link))
                {
                    continue;
                }
                var (path, anchor) = Split(link);
                var target = path switch
                {
                    "" => source,
                    ['/', ..] => path[1..],
                    _ => Collapse(folder + Uri.UnescapeDataString(path)),
                };
                var onDisk = Path.Combine(Root, target);
                if (!File.Exists(onDisk) && !Directory.Exists(onDisk))
                {
                    dead.Add($"{source}: {link} (no such file)");
                }
                else if (anchor.Length > 0 && target.EndsWith(".md", StringComparison.Ordinal) && !Anchors(target).Contains(anchor))
                {
                    dead.Add($"{source}: {link} (no such heading)");
                }
            }
        }

        Assert.True(dead.Count == 0, "Dead links in the documents:\n" + string.Join("\n", dead));
    }

    [Fact]
    public void A_link_to_the_main_branch_names_a_path_git_holds()
    {
        var dead = new List<string>();
        foreach (var (source, text) in SiteTexts().Concat(Documents()))
        {
            foreach (var path in MainBranchLink().Matches(text).Select(match => match.Groups[1].Value.TrimEnd('.', ',', ';', ':', '/')))
            {
                var onDisk = Path.Combine(Root, Uri.UnescapeDataString(path));
                var written = Emitted.Value.ContainsKey(path) && !LearnEmitter.Committed(Emitted.Value).ContainsKey(path);
                if (written || (!File.Exists(onDisk) && !Directory.Exists(onDisk)))
                {
                    dead.Add($"{source}: {path}");
                }
            }
        }

        Assert.True(dead.Count == 0, "Links to the main branch that name a path git does not hold:\n" + string.Join("\n", dead));
    }

    /// <summary>Why a link of the site (<c>/start#install</c>) is dead, or null when it leads to a page, and an id where it names one.</summary>
    private static string? DeadOnSite(string link)
    {
        var (path, id) = Split(link);
        if (Served(path.Split('?')[0]) is not { } served)
        {
            return "no such page";
        }
        var named = id.Length > 0 && served.EndsWith(".html", StringComparison.Ordinal);
        return named && !Ids(served).Contains(Uri.UnescapeDataString(id)) ? "no such id" : null;
    }

    /// <summary>The file a path of the site is served from, as Cloudflare Pages resolves it: the file, its <c>.html</c>, or its folder's index.</summary>
    private static string? Served(string path)
    {
        if (path is "" or "/")
        {
            return "/index.html";
        }
        string[] candidates = path.EndsWith('/') ? [path + "index.html"] : [path, path + ".html", path + "/index.html"];
        return candidates.FirstOrDefault(Site.Value.ContainsKey);
    }

    private static HashSet<string> Ids(string page) =>
        PageIds.GetOrAdd(page, served =>
            Id().Matches(SiteText(served)).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal)
        );

    /// <summary>The anchors of a Markdown document: each heading as GitHub names it, and each id written by hand.</summary>
    private static HashSet<string> Anchors(string document) => DocumentAnchors.GetOrAdd(document, relative =>
        {
            var prose = Prose(DocSampleExtraction.Read(relative), keepCode: true);
            var anchors = Id().Matches(prose).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var heading in Heading().Matches(prose).Select(match => match.Groups[1].Value))
            {
                var shown = Tag().Replace(MarkdownLinkText().Replace(heading, "$1"), "").Trim().ToLowerInvariant();
                var slug = NotInSlug().Replace(shown, "").Replace(' ', '-');
                var repeat = seen.GetValueOrDefault(slug);
                seen[slug] = repeat + 1;
                anchors.Add(repeat == 0 ? slug : $"{slug}-{repeat}");
            }
            return anchors;
        });

    /// <summary>A document without its fenced code, and without its inline code unless <paramref name="keepCode"/>: a link shown as code is not a link.</summary>
    private static string Prose(string text, bool keepCode = false)
    {
        var fenced = false;
        var lines = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            if (
                line.TrimStart().StartsWith("```", StringComparison.Ordinal) || line.TrimStart().StartsWith("~~~", StringComparison.Ordinal)
            )
            {
                fenced = !fenced;
            }
            else if (!fenced)
            {
                lines.Add(keepCode ? line : InlineCode().Replace(line, ""));
            }
        }
        return string.Join('\n', lines);
    }

    /// <summary>The hand-written Markdown: the root's, the guides, and what stands beside the code. The how-to sources are the emitter's.</summary>
    private static IEnumerable<(string Source, string Text)> Documents()
    {
        var files = Directory
            .EnumerateFiles(Root, "*.md")
            .Concat(
                Directory.EnumerateDirectories(Path.Combine(Root, "src")).SelectMany(project => Directory.EnumerateFiles(project, "*.md"))
            )
            .Concat(
                GuideFolders.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Root, folder), "*.md", SearchOption.AllDirectories))
            )
            .Select(path => Path.GetRelativePath(Root, path).Replace('\\', '/'))
            .Where(relative =>
                !relative.Contains("/bin/", StringComparison.Ordinal) && !relative.Contains("/obj/", StringComparison.Ordinal)
            )
            .Append("site/llms.txt");
        return files.Select(relative => (relative, DocSampleExtraction.Read(relative)));
    }

    private static IEnumerable<string> SitePages() => Site.Value.Keys.Where(path => path.EndsWith(".html", StringComparison.Ordinal));

    private static IEnumerable<(string Source, string Text)> SiteTexts() =>
        Site.Value.Keys.Where(path => TextFile().IsMatch(path)).Select(path => ("site" + path, SiteText(path)));

    private static string SiteText(string served) => Site.Value[served] ?? DocSampleExtraction.Read("site" + served);

    private static IReadOnlyDictionary<string, string?> LoadSite()
    {
        const string Folder = "site";
        var strays = LearnEmitter.Strays(Root, Emitted.Value).ToHashSet(StringComparer.Ordinal);
        var site = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(Path.Combine(Root, Folder), "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
            if (!strays.Contains(relative))
            {
                site[relative[Folder.Length..]] = null;
            }
        }
        foreach (var (relative, text) in Emitted.Value.Where(file => file.Key.StartsWith(Folder + "/", StringComparison.Ordinal)))
        {
            site[relative[Folder.Length..]] = text;
        }
        return site;
    }

    private static (string Path, string Fragment) Split(string link)
    {
        var at = link.IndexOf('#', StringComparison.Ordinal);
        return at < 0 ? (link, "") : (link[..at], link[(at + 1)..]);
    }

    /// <summary>A repo-relative path with its <c>.</c> and <c>..</c> segments applied.</summary>
    private static string Collapse(string path)
    {
        var segments = new List<string>();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".." && segments.Count > 0)
            {
                segments.RemoveAt(segments.Count - 1);
            }
            else if (segment is not ("." or ".."))
            {
                segments.Add(segment);
            }
        }
        return string.Join('/', segments);
    }

    [GeneratedRegex(@"\s(?:href|src)=""([^""]+)""")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"\sid=""([^""]+)""")]
    private static partial Regex Id();

    [GeneratedRegex(@"^(?:[a-z][a-z0-9+.-]*:|//)", RegexOptions.IgnoreCase)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"https?://(?:www\.)?useacta\.net(/[^\s""'`<>)\]]*)?")]
    private static partial Regex DomainLink();

    [GeneratedRegex(
        @"(?:github\.com/acta-dotnet/acta/(?:blob|tree|raw)/main/|raw\.githubusercontent\.com/acta-dotnet/acta/(?:refs/heads/)?main/)([^\s""'`<>)\]#?]+)"
    )]
    private static partial Regex MainBranchLink();

    [GeneratedRegex(@"\]\(([^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex MarkdownLinkText();

    [GeneratedRegex(@"^#{1,6}[ \t]+(.*?)[ \t]*#*[ \t]*$", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex InlineCode();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"[^\p{L}\p{N} _-]")]
    private static partial Regex NotInSlug();

    [GeneratedRegex(@"\.(?:html|txt|xml)$")]
    private static partial Regex TextFile();
}
