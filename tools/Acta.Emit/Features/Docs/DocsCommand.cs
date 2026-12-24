using Acta.Emit.Features.Learn;
using Acta.Emit.Shared;
using Acta.Emit.Shared.Model;

namespace Acta.Emit.Features.Docs;

internal static class DocsCommand
{
    internal static int Run() => Emit(RepoRoot.Find());

    /// <summary>Regenerates reference docs under <paramref name="repoRoot"/>. Reused by `schema add`
    /// so a model change keeps docs current (and `check` green) against the same root.</summary>
    internal static int Emit(string repoRoot)
    {
        var model = SchemaModel.Discover();
        var referenceDir = Path.Combine(repoRoot, "docs", "reference");
        Directory.CreateDirectory(referenceDir);

        // .gitattributes keeps docs/reference at LF, so a file written with the platform's line ends shows as changed.
        var dataModelPath = Path.Combine(referenceDir, "data-model.md");
        File.WriteAllText(dataModelPath, DataModelEmitter.EmitDataModelReference(model).ReplaceLineEndings("\n"));
        Console.WriteLine($"  wrote {dataModelPath}");

        var codesPath = Path.Combine(referenceDir, "code-families.md");
        File.WriteAllText(codesPath, CodeFamilyEmitter.EmitCodes().ReplaceLineEndings("\n"));
        Console.WriteLine($"  wrote {codesPath}");

        foreach (var script in ProvisionScriptEmitter.Scripts)
        {
            var schemaPath = ProvisionScriptEmitter.PathFor(repoRoot, script);
            File.WriteAllText(schemaPath, ProvisionScriptEmitter.Emit(repoRoot, script));
            Console.WriteLine($"  wrote {schemaPath}");
        }

        return LearnEmitter.Write(repoRoot);
    }
}
