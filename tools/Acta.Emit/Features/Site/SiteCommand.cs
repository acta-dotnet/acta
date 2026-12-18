using System.IO.Compression;
using Acta.Emit.Features.Learn;
using Acta.Emit.Shared;

namespace Acta.Emit.Features.Site;

/// <summary>
/// The site as it is published: writes the Learn section's pages, which git does not hold, then packs the
/// <c>site</c> folder into <c>artifacts/site.zip</c> with its files at the archive's root, the upload a Cloudflare
/// Pages deployment takes.
/// </summary>
internal static class SiteCommand
{
    /// <summary>Where the bundle is written, under the repo root.</summary>
    internal const string Bundle = "artifacts/site.zip";

    /// <summary>The most files Cloudflare Pages takes in one upload through its dashboard.</summary>
    private const int UploadLimit = 1000;

    internal static int Run() => Pack(RepoRoot.Find());

    internal static int Pack(string repoRoot)
    {
        var exit = LearnEmitter.Write(repoRoot);
        if (exit != 0)
        {
            return exit;
        }

        var site = Path.Combine(repoRoot, "site");
        var bundle = LearnLibrary.PathOf(repoRoot, Bundle);
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        File.Delete(bundle);
        ZipFile.CreateFromDirectory(site, bundle, CompressionLevel.SmallestSize, includeBaseDirectory: false);

        var files = Directory.EnumerateFiles(site, "*", SearchOption.AllDirectories).Count();
        Console.WriteLine($"  wrote {bundle}: the site in {files} files");
        if (files > UploadLimit)
        {
            Console.Error.WriteLine($"  The dashboard's upload takes at most {UploadLimit} files; this bundle holds more.");
        }
        return 0;
    }
}
