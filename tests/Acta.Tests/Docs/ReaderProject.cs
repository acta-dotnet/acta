using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Acta.Generators;
using Acta.Tests.Generators;
using Microsoft.AspNetCore.Builder;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Acta.Tests.Docs;

/// <summary>
/// Builds a document's C# in memory as the project a reader pastes it into, with Acta's generators and analyzers, so
/// code that calls an API <c>src/</c> no longer has fails a test instead of the reader's build.
/// </summary>
internal static class ReaderProject
{
    /// <summary>The usings <c>Microsoft.NET.Sdk</c> adds to every file of a project with ImplicitUsings on.</summary>
    private const string ConsoleUsings = """
        global using global::System;
        global using global::System.Collections.Generic;
        global using global::System.IO;
        global using global::System.Linq;
        global using global::System.Net.Http;
        global using global::System.Threading;
        global using global::System.Threading.Tasks;
        """;

    /// <summary>The same for <c>Microsoft.NET.Sdk.Web</c>, which adds its own to the base SDK's.</summary>
    private const string WebUsings = $"""
        {ConsoleUsings}
        global using global::Microsoft.AspNetCore.Builder;
        global using global::Microsoft.AspNetCore.Hosting;
        global using global::Microsoft.AspNetCore.Http;
        global using global::Microsoft.AspNetCore.Routing;
        global using global::Microsoft.Extensions.Configuration;
        global using global::Microsoft.Extensions.DependencyInjection;
        global using global::Microsoft.Extensions.Hosting;
        global using global::Microsoft.Extensions.Logging;
        global using global::System.Net.Http.Json;
        """;

    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    /// <summary>The folder of the framework every project references.</summary>
    private static readonly string? BaseFramework = Path.GetDirectoryName(typeof(object).Assembly.Location);

    /// <summary>The folder of the framework the Web SDK adds.</summary>
    private static readonly string? WebFramework = Path.GetDirectoryName(typeof(WebApplication).Assembly.Location);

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

    /// <summary>
    /// The errors of a <c>dotnet new web</c> project that references Acta's dashboard and one provider. The test host
    /// loads more (the other providers, the test libraries), and a program that needs one of those must fail.
    /// </summary>
    public static Task<IReadOnlyList<string>> WebErrorsAsync(
        string rootNamespace,
        string provider,
        IEnumerable<(string File, string Code)> files
    ) => ErrorsAsync(rootNamespace, WebUsings, References(WebFramework, "Acta.Dashboard", provider), files);

    /// <summary>
    /// The errors of a <c>dotnet new console</c> project that references one provider and
    /// <c>Microsoft.Extensions.Hosting</c>, so code that needs ASP.NET Core or another package fails.
    /// </summary>
    public static Task<IReadOnlyList<string>> ConsoleErrorsAsync(
        string rootNamespace,
        string provider,
        IEnumerable<(string File, string Code)> files
    ) => ErrorsAsync(rootNamespace, ConsoleUsings, References(null, "Microsoft.Extensions.Hosting", provider), files);

    /// <summary>
    /// What the project compiles against: the base framework, the framework its SDK adds, and the assemblies its
    /// packages bring. A package brings its own assembly and every assembly that one references, directly or through
    /// another, as a package reference brings its dependencies.
    /// </summary>
    private static IEnumerable<MetadataReference> References(string? sdkFramework, params string[] packages)
    {
        var hosted = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var byName = hosted.ToLookup(path => Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase);
        var brought = new HashSet<string>();
        var open = new Stack<string>(packages);
        while (open.TryPop(out var name))
        {
            if (byName[name].FirstOrDefault() is not { } path || !brought.Add(path))
            {
                continue;
            }

            using var file = new PEReader(File.OpenRead(path));
            var metadata = file.GetMetadataReader();
            foreach (var reference in metadata.AssemblyReferences)
            {
                open.Push(metadata.GetString(metadata.GetAssemblyReference(reference).Name));
            }
        }

        return hosted
            .Where(path =>
                Path.GetDirectoryName(path) is { } folder && (folder == BaseFramework || folder == sdkFramework) || brought.Contains(path)
            )
            .Select(TestReferences.FromFile);
    }

    /// <summary>
    /// Builds the files as the reader's project builds them and returns every error, each with its source line: the
    /// generators' errors, then the compiler's, then the analyzers'. A generator or an analyzer that throws reports only a
    /// warning and checks nothing more, so that warning counts as an error here.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ErrorsAsync(
        string rootNamespace,
        string implicitUsings,
        IEnumerable<MetadataReference> references,
        IEnumerable<(string File, string Code)> files
    )
    {
        var compilation = CSharpCompilation.Create(
            rootNamespace,
            [
                .. files.Select(file => CSharpSyntaxTree.ParseText(file.Code, ParseOptions, path: file.File)),
                CSharpSyntaxTree.ParseText(implicitUsings, ParseOptions, path: $"{rootNamespace}.GlobalUsings.g.cs"),
            ],
            references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable)
        );

        CSharpGeneratorDriver
            .Create(Generators, parseOptions: ParseOptions, optionsProvider: new TestConfigOptionsProvider(rootNamespace))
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
}
