using System.Collections.Immutable;
using Acta.Generators;
using Acta.Tests.Generators;
using Microsoft.AspNetCore.Builder;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Docs;

/// <summary>
/// The first-project tutorial's program builds at each stage the reader reaches, compiled as the reader's
/// <c>dotnet new web -n Reports</c> project with Acta's generators, so a listing that calls an API <c>src/</c> no longer
/// has fails here instead of in the reader's terminal.
/// </summary>
public sealed class TutorialListingTests
{
    private const string Tutorial = "site/learn/first-project.html";
    private const string FirstVersion = "first version";
    private const string FinalVersion = "final version";
    private const string JobLineVersion = "replace the [Job] line";

    /// <summary>The usings the Web SDK adds to every file of a project with ImplicitUsings on.</summary>
    private const string ImplicitUsings = """
        global using global::Microsoft.AspNetCore.Builder;
        global using global::Microsoft.AspNetCore.Hosting;
        global using global::Microsoft.AspNetCore.Http;
        global using global::Microsoft.AspNetCore.Routing;
        global using global::Microsoft.Extensions.Configuration;
        global using global::Microsoft.Extensions.DependencyInjection;
        global using global::Microsoft.Extensions.Hosting;
        global using global::Microsoft.Extensions.Logging;
        global using global::System;
        global using global::System.Collections.Generic;
        global using global::System.IO;
        global using global::System.Linq;
        global using global::System.Net.Http;
        global using global::System.Net.Http.Json;
        global using global::System.Threading;
        global using global::System.Threading.Tasks;
        """;

    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    /// <summary>The folders of the two frameworks a Web SDK project references.</summary>
    private static readonly string?[] Frameworks =
    [
        Path.GetDirectoryName(typeof(object).Assembly.Location),
        Path.GetDirectoryName(typeof(WebApplication).Assembly.Location),
    ];

    /// <summary>
    /// What the reader's project references: the two frameworks, and the Acta assemblies its two packages bring. The
    /// test host loads more (the other providers, the test libraries), and a listing that needs one of those must fail.
    /// </summary>
    private static readonly MetadataReference[] References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path =>
                Frameworks.Contains(Path.GetDirectoryName(path))
                || Path.GetFileNameWithoutExtension(path) is "Acta" or "Acta.Sqlite" or "Acta.AspNetCore" or "Acta.Dashboard"
            )
            .Select(path => MetadataReference.CreateFromFile(path)),
    ];

    /// <summary>Every generator in the assembly the Acta package ships as its analyzer, all run in one pass as a build runs them.</summary>
    private static readonly ISourceGenerator[] Generators =
    [
        .. typeof(ActaManifestGenerator)
            .Assembly.GetTypes()
            .Where(type => type.IsDefined(typeof(GeneratorAttribute), inherit: false))
            .Select(type => ((IIncrementalGenerator)Activator.CreateInstance(type)!).AsSourceGenerator()),
    ];

    /// <summary>The analyzers that same assembly ships, whose errors stop the reader's build as a compiler error does.</summary>
    private static readonly ImmutableArray<DiagnosticAnalyzer> Analyzers =
    [
        .. typeof(ActaManifestGenerator)
            .Assembly.GetTypes()
            .Where(type => type.IsDefined(typeof(DiagnosticAnalyzerAttribute), inherit: false))
            .Select(type => (DiagnosticAnalyzer)Activator.CreateInstance(type)!),
    ];

    [Fact]
    public void The_tutorial_shows_each_csharp_listing_once()
    {
        (string File, string Note)[] expected =
        [
            ("SalesFiles.cs", ""),
            ("SalesReportJobs.cs", FirstVersion),
            ("SalesReportJobs.cs", JobLineVersion),
            ("SalesReportJobs.cs", FinalVersion),
            ("Program.cs", FirstVersion),
            ("Program.cs", FinalVersion),
        ];

        var found = DocSampleExtraction
            .FileListings(DocSampleExtraction.Read(Tutorial))
            .Where(listing => listing.File.EndsWith(".cs", StringComparison.Ordinal))
            .Select(listing => (listing.File, listing.Note));

        Assert.Equal(expected.Order(), found.Order());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task The_tutorial_program_builds_at_each_stage(int stage)
    {
        var files = Stage(DocSampleExtraction.Read(Tutorial), stage);
        var errors = await ErrorsAsync(files);

        Assert.True(
            errors.Count == 0,
            $"{Tutorial}, stage {stage} ({string.Join("; ", files.Select(f => f.Note.Length == 0 ? f.File : $"{f.File}, {f.Note}"))}) "
                + "does not build as the reader's project:\n  "
                + string.Join("\n  ", errors)
        );
    }

    /// <summary>
    /// The tutorial's C# files as the reader has them at a stage: 1 after the first program, 2 after the retry policy
    /// replaces the <c>[Job]</c> line, 3 after the final versions.
    /// </summary>
    private static (string File, string Note, string Code)[] Stage(string html, int stage)
    {
        var listings = DocSampleExtraction.FileListings(html);
        (string File, string Note, string Code) Listing(string file, string note) =>
            listings.Single(listing => listing.File == file && listing.Note == note);

        return stage switch
        {
            1 => [Listing("SalesFiles.cs", ""), Listing("SalesReportJobs.cs", FirstVersion), Listing("Program.cs", FirstVersion)],
            2 =>
            [
                Listing("SalesFiles.cs", ""),
                WithJobLine(Listing("SalesReportJobs.cs", FirstVersion), Listing("SalesReportJobs.cs", JobLineVersion).Code),
                Listing("Program.cs", FirstVersion),
            ],
            3 => [Listing("SalesFiles.cs", ""), Listing("SalesReportJobs.cs", FinalVersion), Listing("Program.cs", FinalVersion)],
            _ => throw new ArgumentOutOfRangeException(nameof(stage)),
        };
    }

    /// <summary>
    /// Builds the files as the reader's project builds them and returns every error, each with its source line: the
    /// generators' errors, then the compiler's, then the analyzers'. A generator or an analyzer that throws reports only a
    /// warning and checks nothing more, so that warning counts as an error here.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ErrorsAsync(IEnumerable<(string File, string Note, string Code)> files)
    {
        var compilation = CSharpCompilation.Create(
            "Reports",
            [
                .. files.Select(file => CSharpSyntaxTree.ParseText(file.Code, ParseOptions, path: file.File)),
                CSharpSyntaxTree.ParseText(ImplicitUsings, ParseOptions, path: "Reports.GlobalUsings.g.cs"),
            ],
            References,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable)
        );

        CSharpGeneratorDriver
            .Create(Generators, parseOptions: ParseOptions, optionsProvider: new TestConfigOptionsProvider("Reports"))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        return
        [
            .. generatorDiagnostics
                .Concat(output.GetDiagnostics())
                .Concat(await output.WithAnalyzers(Analyzers).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken))
                .Where(d => d.Severity == DiagnosticSeverity.Error || d.Id is "CS8784" or "CS8785" or "AD0001")
                .Select(d =>
                    d.Location.SourceTree is { } tree
                        ? $"{d}\n      {tree.GetText().Lines[d.Location.GetLineSpan().StartLinePosition.Line].ToString().Trim()}"
                        : d.ToString()
                ),
        ];
    }

    /// <summary>The listing with its one <c>[Job(...)]</c> line swapped for <paramref name="line"/>, as the reader is told to.</summary>
    private static (string File, string Note, string Code) WithJobLine((string File, string Note, string Code) listing, string line)
    {
        var lines = listing.Code.Split('\n');
        var index = Assert.Single(Enumerable.Range(0, lines.Length), i =>
            lines[i].TrimStart().StartsWith("[Job(", StringComparison.Ordinal)
        );
        lines[index] = line;
        return (listing.File, $"{listing.Note} with the [Job] line replaced", string.Join('\n', lines));
    }
}
