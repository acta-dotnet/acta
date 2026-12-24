using Acta.Generators;
using Acta.Generators.Internal;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Acta.Tests.Generators;

/// <summary>
/// Every incremental generator has a test that runs it again after an unrelated edit. A generator whose cached values are
/// new after every edit, as the compiler's symbols are, writes its output again on each edit in a project, and only such a
/// test shows it.
/// </summary>
public sealed class GeneratorRerunTests
{
    [Fact]
    public void Every_generator_has_a_rerun_test()
    {
        var tests = string.Concat(Directory.EnumerateFiles(GeneratorTests(), "*.cs").Select(File.ReadAllText));
        Type[] generators =
        [
            .. new[] { typeof(ActaManifestGenerator).Assembly, typeof(CodeGenerator).Assembly }
                .SelectMany(assembly => assembly.GetTypes())
                .Where(type => type.IsClass && typeof(IIncrementalGenerator).IsAssignableFrom(type)),
        ];

        Assert.NotEmpty(generators);
        Assert.All(generators, generator => Assert.Matches($@"AssertNoOutputReruns\(\s*new {generator.Name}\(\)", tests));
    }

    [Fact]
    public void An_unrelated_edit_leaves_the_runtime_schema_cached()
    {
        var ct = TestContext.Current.CancellationToken;
        var compilation = CSharpCompilation.Create("RuntimeSchema", [CSharpSyntaxTree.ParseText("", cancellationToken: ct)]);

        GeneratorRerun.AssertNoOutputReruns(
            new ActaRuntimeSchemaGenerator(),
            compilation,
            new EntityFile("ThingEntity.cs", "[DbTable(\"things\")] public sealed class ThingEntity { }")
        );
    }

    private static string GeneratorTests()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Acta.slnx")))
            {
                return Path.Combine(directory.FullName, "tests", "Acta.Tests", "Generators");
            }
        }

        throw new InvalidOperationException("No Acta.slnx above " + AppContext.BaseDirectory);
    }

    private sealed class EntityFile(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
