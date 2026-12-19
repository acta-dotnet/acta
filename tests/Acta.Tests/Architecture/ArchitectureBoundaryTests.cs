using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Acta.Tests.Architecture;

/// <summary>Locks the dependency and source-layout boundaries in CONTRIBUTING.md, "Source layout".</summary>
public sealed class ArchitectureBoundaryTests
{
    private static readonly string[] ProviderProjects = ["Acta.Postgres", "Acta.SqlServer", "Acta.Sqlite"];

    /// <summary>
    /// Concrete schema migrators are implementation mechanics, not a consumer contract: a consumer applies
    /// the migrations through <c>jobs migrate</c>, the public <c>{Provider}Migrations</c> class, or
    /// MigrateOnStartup, so the migrator classes stay internal.
    /// </summary>
    [Fact]
    public void Provider_schema_migrators_are_internal()
    {
        string[] migrators =
        [
            "Acta.Postgres.PostgresSchemaMigrator, Acta.Postgres",
            "Acta.SqlServer.SqlServerSchemaMigrator, Acta.SqlServer",
            "Acta.Sqlite.SqliteSchemaMigrator, Acta.Sqlite",
        ];
        foreach (var name in migrators)
        {
            var type = Type.GetType(name, throwOnError: true)!;
            Assert.False(type.IsPublic, $"{type.FullName} must stay internal.");
        }
    }

    /// <summary>
    /// The operations adapter references only the core Acta assembly: provider and schema capabilities arrive through
    /// SDK types (SqlProviderOptions), never through a provider or dashboard assembly, while sharing Acta's internal
    /// validation, code-manifest, and payload-depth helpers via <c>InternalsVisibleTo</c>.
    /// </summary>
    [Fact]
    public void AspNetCore_references_only_core_acta()
    {
        var references = typeof(ActaEndpointRouteBuilderExtensions)
            .Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .ToArray();
        Assert.Contains("Acta", references);
        Assert.DoesNotContain(references, name => name!.StartsWith("Acta.", StringComparison.Ordinal));
    }

    /// <summary>
    /// The dashboard sees Acta only through the HTTP API: it references Acta.AspNetCore and no other Acta assembly, so it
    /// names no type of Acta and adds no operation of its own, and the API references no dashboard.
    /// </summary>
    [Fact]
    public void Dashboard_references_only_the_http_api()
    {
        var references = typeof(ActaDashboardEndpointRouteBuilderExtensions)
            .Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .ToArray();
        Assert.Contains("Acta.AspNetCore", references);
        Assert.DoesNotContain(references, name => name != "Acta.AspNetCore" && name!.StartsWith("Acta", StringComparison.Ordinal));
        Assert.DoesNotContain(
            "Acta.Dashboard",
            typeof(ActaEndpointRouteBuilderExtensions).Assembly.GetReferencedAssemblies().Select(reference => reference.Name)
        );
    }

    /// <summary>
    /// No shipped assembly may reference the non-packable repo-internal <c>Acta.SchemaModel</c> or
    /// <c>Acta.Generators.Internal</c> assemblies: entities, schema attributes, and DDL metadata stay out of
    /// every consumer package.
    /// </summary>
    [Fact]
    public void Shipped_assemblies_never_reference_schema_model_or_internal_generators()
    {
        var failures = new List<string>();
        foreach (var assembly in ShippedCode.Assemblies)
        {
            var name = assembly.GetName().Name!;
            foreach (var referenced in assembly.GetReferencedAssemblies())
            {
                if (referenced.Name is "Acta.SchemaModel" or "Acta.Generators.Internal")
                {
                    failures.Add($"{name} references {referenced.Name}");
                }
            }
        }

        var repoRoot = ResolveRepoRoot();
        foreach (var projectFile in Directory.EnumerateFiles(Path.Combine(repoRoot, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            var document = XDocument.Load(projectFile);
            if (string.Equals(document.Descendants("IsPackable").FirstOrDefault()?.Value, "false", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var project = Relative(repoRoot, projectFile);
            foreach (var reference in document.Descendants("ProjectReference"))
            {
                var include = reference.Attribute("Include")?.Value ?? "";
                if (include.Contains("Acta.SchemaModel", StringComparison.OrdinalIgnoreCase))
                {
                    failures.Add($"{project} has a ProjectReference to Acta.SchemaModel");
                }

                if (
                    include.Contains("Acta.Generators.Internal", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(reference.Attribute("ReferenceOutputAssembly")?.Value, "false", StringComparison.OrdinalIgnoreCase)
                )
                {
                    failures.Add($"{project} references Acta.Generators.Internal output assembly");
                }
            }
        }

        Assert.True(
            failures.Count == 0,
            "Shipped libraries must never reference repo-internal assemblies:\n" + string.Join("\n", failures)
        );
    }

    /// <summary>
    /// The projects EF Core may reach: Acta.EntityFrameworkCore, its tests, its how-tos, and Acta.Tests, whose gates over
    /// every shipped assembly (the public API baseline, <c>ShippedCode</c>) load the package.
    /// </summary>
    private static readonly string[] EntityFrameworkCoreProjects =
    [
        "src/Acta.EntityFrameworkCore/Acta.EntityFrameworkCore.csproj",
        "tests/Acta.Tests.EntityFrameworkCore/Acta.Tests.EntityFrameworkCore.csproj",
        "learn/000-fundamentals/030-enqueue-with-ef-core/030-enqueue-with-ef-core.csproj",
        "learn/200-durable-execution/228-database-step-ef-core/228-database-step-ef-core.csproj",
        "tests/Acta.Tests/Acta.Tests.csproj",
    ];

    /// <summary>
    /// Every other project in the repository, the runtime, the providers, the HTTP API, the dashboard and the test host
    /// among them, stays free of EF Core: this walks each project's direct package references and its full
    /// ProjectReference closure, so a reference to Acta.EntityFrameworkCore, as a project or as a package, fails too.
    /// </summary>
    [Fact]
    public void EntityFrameworkCore_reaches_only_its_package_its_tests_and_its_how_tos()
    {
        var repoRoot = ResolveRepoRoot();
        var failures = new List<string>();
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projectFile in Directory.EnumerateFiles(repoRoot, "*.csproj", SearchOption.AllDirectories))
        {
            var directory = Path.GetDirectoryName(projectFile)!;
            // A worktree under this root's .claude folder is another checkout of the repository, with a copy of every
            // project. The path is taken from the root, since this checkout may itself be such a worktree.
            if (
                directory.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || directory.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.GetRelativePath(repoRoot, directory).StartsWith(".claude" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            )
            {
                continue;
            }

            var project = Relative(repoRoot, projectFile);
            if (EntityFrameworkCoreProjects.Contains(project, StringComparer.Ordinal))
            {
                allowed.Add(project);
                continue;
            }
            var leaks = ProjectPackageClosure(projectFile)
                .Where(package => package.Contains("EntityFrameworkCore", StringComparison.OrdinalIgnoreCase))
                .OrderBy(package => package, StringComparer.Ordinal);
            failures.AddRange(leaks.Select(package => $"{project} references '{package}'"));
        }
        failures.AddRange(EntityFrameworkCoreProjects.Where(p => !allowed.Contains(p)).Select(p => $"{p} is listed but does not exist"));

        Assert.True(
            failures.Count == 0,
            "EF Core reached a project outside Acta.EntityFrameworkCore, its tests, its how-tos, and Acta.Tests:\n"
                + string.Join("\n", failures)
        );
    }

    private static IEnumerable<string> ProjectPackageClosure(string projectFile)
    {
        var packages = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(projectFile);

        while (pending.Count > 0)
        {
            var path = Path.GetFullPath(pending.Pop());
            if (!File.Exists(path) || !visited.Add(path))
            {
                continue;
            }

            var document = XDocument.Load(path);
            foreach (var package in PackageReferenceNames(document))
            {
                packages.Add(package);
            }

            var projectDirectory = Path.GetDirectoryName(path)!;
            foreach (var reference in document.Descendants("ProjectReference"))
            {
                var include = reference.Attribute("Include")?.Value;
                if (!string.IsNullOrEmpty(include))
                {
                    pending.Push(Path.Combine(projectDirectory, include.Replace('\\', Path.DirectorySeparatorChar)));
                }
            }
        }

        return packages;
    }

    private static IEnumerable<string> PackageReferenceNames(XDocument project) =>
        project.Descendants("PackageReference").Select(reference => reference.Attribute("Include")?.Value).OfType<string>();

    [Fact]
    public void Source_layout_respects_feature_and_provider_ownership()
    {
        var repoRoot = ResolveRepoRoot();
        var sourceRoot = Path.Combine(repoRoot, "src");
        var failures = new List<string>();

        if (Directory.Exists(Path.Combine(sourceRoot, "Acta", "Features")))
        {
            failures.Add("Acta contains a product Features folder.");
        }

        string[] horizontalNames = ["Api", "Services", "Rules", "Stores", "Delivery"];
        foreach (var projectRoot in Directory.EnumerateDirectories(sourceRoot))
        {
            var featuresRoot = Path.Combine(projectRoot, "Features");
            if (!Directory.Exists(featuresRoot))
            {
                continue;
            }

            failures.AddRange(
                Directory
                    .EnumerateDirectories(featuresRoot, "*", SearchOption.AllDirectories)
                    .Where(path => horizontalNames.Contains(Path.GetFileName(path), StringComparer.Ordinal))
                    .Select(path => $"horizontal feature folder: {Relative(repoRoot, path)}")
            );

            var sharedRoot = Path.Combine(featuresRoot, "Shared");
            if (Directory.Exists(sharedRoot))
            {
                var rootNamespace = ProjectRootNamespace(projectRoot);
                var siblingUsing = new Regex(
                    @"^using\s+(?:global::)?" + Regex.Escape(rootNamespace) + @"\.Features\.(?!Shared(?:\.|;))",
                    RegexOptions.Multiline | RegexOptions.Compiled
                );
                foreach (var file in Directory.EnumerateFiles(sharedRoot, "*.cs", SearchOption.AllDirectories))
                {
                    if (siblingUsing.IsMatch(File.ReadAllText(file)))
                    {
                        failures.Add($"root Shared depends on a consuming feature: {Relative(repoRoot, file)}");
                    }
                }
            }
        }

        foreach (var provider in ProviderProjects)
        {
            var providerRoot = Path.Combine(sourceRoot, provider);
            // Stores are consolidated into shared Acta implementations; a provider owns no
            // store classes anywhere, only its dialect, options, bootstrap, migrations, and SQL.
            var stores = Directory.EnumerateFiles(providerRoot, "*Store.cs", SearchOption.AllDirectories).ToArray();
            failures.AddRange(stores.Select(path => $"provider retains a feature store after consolidation: {Relative(repoRoot, path)}"));
            failures.AddRange(
                Directory
                    .EnumerateFiles(providerRoot, "*Rule.cs", SearchOption.AllDirectories)
                    .Select(path => $"provider-independent rule lives in a provider: {Relative(repoRoot, path)}")
            );
        }

        Assert.True(failures.Count == 0, "Architecture source-layout violations:\n" + string.Join("\n", failures));
    }

    /// <summary>
    /// Vertical-slice projects (<c>Acta</c> and <c>Acta.AspNetCore</c>) organize code by capability and operation slice
    /// (<c>Operations/&lt;Group&gt;/&lt;Operation&gt;/</c>), never horizontal catch-all layers (<c>Services</c>,
    /// <c>Repositories</c>, <c>Managers</c>, <c>Helpers</c>, <c>Utils</c>, <c>Utilities</c>, <c>Common</c>).
    /// </summary>
    [Fact]
    public void Vertical_slice_projects_contain_no_horizontal_catch_all_folders()
    {
        var repoRoot = ResolveRepoRoot();
        string[] projects = ["src/Acta", "src/Acta.AspNetCore"];
        var banned = new HashSet<string>(
            ["Services", "Repositories", "Managers", "Helpers", "Utils", "Utilities", "Common"],
            StringComparer.OrdinalIgnoreCase
        );
        var violations = new List<string>();

        foreach (var project in projects)
        {
            var root = Path.Combine(repoRoot, project);
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                var rel = Relative(repoRoot, dir);
                if (rel.Contains("/bin/", StringComparison.Ordinal) || rel.Contains("/obj/", StringComparison.Ordinal))
                {
                    continue;
                }
                var leaf = Path.GetFileName(dir);
                if (banned.Contains(leaf))
                {
                    violations.Add($"{rel}: banned horizontal catch-all folder '{leaf}'");
                }
            }
        }

        ArchitectureAssert.NoViolations(
            violations,
            "Organize code into vertical slices under Operations/<Group>/<Operation>/ or a named capability folder (CONTRIBUTING.md)."
        );
    }

    private static string ProjectRootNamespace(string projectRoot)
    {
        var projectFile = Directory.EnumerateFiles(projectRoot, "*.csproj").Single();
        var project = XDocument.Load(projectFile);
        return project.Descendants("RootNamespace").Select(element => element.Value).FirstOrDefault()
            ?? Path.GetFileNameWithoutExtension(projectFile);
    }

    private static string Relative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    private static string ResolveRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Acta.slnx")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new InvalidOperationException("Could not locate Acta.slnx from " + AppContext.BaseDirectory);
    }
}
