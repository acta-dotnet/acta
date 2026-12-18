using System.Text.RegularExpressions;
using Acta.Emit.Features.Verify;

namespace Acta.Emit.Features.Learn;

/// <summary>
/// The Learn section as files: one page and one Markdown twin per how-to and per tutorial, a redirect page at each
/// old address the sections file lists, the section's front page, the index of the twins, the section's sitemap, and the
/// table of how-tos in the reference docs. Nothing here is edited by hand: a change to a program, a README, a
/// <c>TUTORIAL.md</c> or the sections file changes what is emitted.
/// </summary>
internal static partial class LearnEmitter
{
    private const string Pages = "site/learn";

    /// <summary>The first project is the one page under <c>site/learn/</c> written by hand.</summary>
    private static readonly string HandKept = Path.GetFileName(LearnPages.FirstProject);

    /// <summary>
    /// Every emitted file by its repo-relative path. A root with no programs has no Learn section, which is what the
    /// throwaway roots of the schema commands' tests are.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Emit(string repoRoot)
    {
        var emitted = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(LearnLibrary.PathOf(repoRoot, LearnLibrary.Root)))
        {
            return emitted;
        }

        var library = LearnLibrary.Load(repoRoot);
        var pages = new LearnPages(library, repoRoot);
        foreach (var entry in library.Ordered)
        {
            emitted[$"{Pages}/{entry.Folder}.html"] = pages.HowToPage(entry);
            emitted[$"{Pages}/{entry.Folder}.md"] = pages.HowToMarkdown(entry);
        }
        foreach (var (slug, entry) in library.Redirects)
        {
            emitted[$"{Pages}/{slug}.html"] = LearnPages.Redirect(entry);
            emitted[$"{Pages}/{slug}.md"] = LearnPages.RedirectMarkdown(entry);
        }
        emitted["site/learn.html"] = pages.Hub();
        emitted[$"{Pages}/index.md"] = pages.IndexMarkdown();
        emitted[$"{Pages}/sitemap.xml"] = pages.SiteMap();
        emitted[LearnPages.Table] = pages.TableDocument();
        foreach (var tutorial in library.Tutorials)
        {
            var (page, twin) = ($"{Pages}/{tutorial.Name}.html", $"{Pages}/{tutorial.Name}.md");
            if (emitted.ContainsKey(page) || emitted.ContainsKey(twin) || page == LearnPages.FirstProject)
            {
                throw new LearnException($"{tutorial.Dir} would be written to {page}, which another page of the section has");
            }
            emitted[page] = pages.TutorialPage(tutorial);
            emitted[twin] = pages.TutorialMarkdown(tutorial);
        }

        foreach (var file in emitted.Keys.ToList())
        {
            emitted[file] = emitted[file].Replace("\r\n", "\n", StringComparison.Ordinal);
        }

        // Every link into the section must land on a page or a Markdown twin that is emitted.
        foreach (var (file, text) in emitted.Where(pair => pair.Key.StartsWith(Pages, StringComparison.Ordinal)))
        {
            foreach (Match link in LearnLink().Matches(text))
            {
                var target = "site" + Fragment().Replace(link.Groups[1].Value, "");
                if (!emitted.ContainsKey(target) && !emitted.ContainsKey(target + ".html") && target + ".html" != LearnPages.FirstProject)
                {
                    throw new LearnException($"{file} links to {link.Groups[1].Value}, which does not exist");
                }
            }
        }
        return emitted;
    }

    /// <summary>Emitted files that are missing on disk or no longer what would be emitted.</summary>
    public static IReadOnlyList<string> Stale(string repoRoot, IReadOnlyDictionary<string, string> emitted) =>
        emitted
            .Where(pair =>
            {
                var path = LearnLibrary.PathOf(repoRoot, pair.Key);
                return !File.Exists(path) || !CheckCommand.NewlineEqual(File.ReadAllText(path), pair.Value);
            })
            .Select(pair => pair.Key)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Files under <c>site/learn/</c> that no program stands behind any more.</summary>
    public static IReadOnlyList<string> Strays(string repoRoot, IReadOnlyDictionary<string, string> emitted)
    {
        var directory = LearnLibrary.PathOf(repoRoot, Pages);
        if (emitted.Count == 0 || !Directory.Exists(directory))
        {
            return [];
        }
        return Directory
            .EnumerateFiles(directory)
            .Select(path => Path.GetFileName(path)!)
            .Where(name => name != HandKept && !emitted.ContainsKey($"{Pages}/{name}"))
            .Select(name => $"{Pages}/{name}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Writes the section and removes its strays; answers the exit code.</summary>
    public static int Write(string repoRoot)
    {
        IReadOnlyDictionary<string, string> emitted;
        try
        {
            emitted = Emit(repoRoot);
        }
        catch (LearnException stop)
        {
            Console.Error.WriteLine($"  learn: {stop.Message}");
            return 1;
        }

        foreach (var stray in Strays(repoRoot, emitted))
        {
            File.Delete(LearnLibrary.PathOf(repoRoot, stray));
        }
        foreach (var (file, text) in emitted)
        {
            var path = LearnLibrary.PathOf(repoRoot, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        if (emitted.Count > 0)
        {
            Console.WriteLine(
                $"  wrote {emitted.Count} files of the Learn section: the how-tos and tutorials under {Pages} and {LearnPages.Table}"
            );
        }
        return 0;
    }

    /// <summary>
    /// The emitted files git holds, which are the ones outside <c>site/</c>: the pages are written when the site is
    /// served or packed.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Committed(IReadOnlyDictionary<string, string> emitted) =>
        emitted.Where(pair => !pair.Key.StartsWith("site/", StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Emits the section, which holds its sources to the rules, and compares the files git holds with what is on disk;
    /// answers how many findings it printed.
    /// </summary>
    public static int Check(string repoRoot)
    {
        IReadOnlyDictionary<string, string> emitted;
        try
        {
            emitted = Emit(repoRoot);
        }
        catch (LearnException stop)
        {
            Console.Error.WriteLine($"  LEARN:   {stop.Message}");
            return 1;
        }

        var stale = Stale(repoRoot, Committed(emitted));
        foreach (var file in stale)
        {
            Console.Error.WriteLine($"  DRIFT:   {file} (run `Acta.Emit docs`)");
        }
        if (stale.Count == 0 && emitted.Count > 0)
        {
            Console.WriteLine($"  ok:      the how-tos and tutorials emit, and {LearnPages.Table} is the table they emit");
        }
        return stale.Count;
    }

    [GeneratedRegex(@"(?:href=""|\]\()(/learn(?:/[^""#)\s]*)?)")]
    private static partial Regex LearnLink();

    [GeneratedRegex(@"[#?].*$")]
    private static partial Regex Fragment();
}
