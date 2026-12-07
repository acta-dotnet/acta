using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Acta.Generators.ActaManifestGenerator;
using static Acta.Generators.JobSignatureReader;
using static Acta.Generators.ManifestSourceWriter;

namespace Acta.Generators;

/// <summary>
/// Emits AOT-safe module-initializer registrations for types marked with <c>[JobContract(jobNamespace, jobName)]</c>,
/// so enqueue-only hosts can call <c>IJobs.EnqueueAsync(input)</c> without referencing the worker assembly.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class JobContractGenerator : IIncrementalGenerator
{
    internal const string JobContractAttributeMetadataName = "Acta.JobContractAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var contracts = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                JobContractAttributeMetadataName,
                predicate: static (node, _) => node is TypeDeclarationSyntax,
                transform: static (ctx, _) => TransformContract(ctx)
            )
            .Where(static c => c is not null)
            .Select(static (c, _) => c!);

        var customFormats = context
            .SyntaxProvider.ForAttributeWithMetadataName(
                JobPayloadFormatDeclarationAttributeMetadataName,
                predicate: static (node, _) => node is ClassDeclarationSyntax,
                transform: static (ctx, _) => TransformFormat(ctx)
            )
            .Where(static f => f is not null)
            .Select(static (f, _) => f!.Value);

        var rootNamespace = RootNamespace(context);
        var isFramework = context.CompilationProvider.Select(static (c, _) => c.AssemblyName is "Acta");

        var collected = contracts.Collect().Combine(customFormats.Collect()).Combine(rootNamespace).Combine(isFramework);
        context.RegisterSourceOutput(collected, static (spc, tuple) =>
            Emit(spc, tuple.Left.Left.Left, tuple.Left.Left.Right, tuple.Left.Right, tuple.Right)
        );
    }

    private static CustomFormatInfo? TransformFormat(GeneratorAttributeSyntaxContext ctx) =>
        TransformPayloadFormat(ctx) is { } format ? new CustomFormatInfo(format.Id, format.Name, format.ImplementsSerializer) : null;

    private static DiscoveredContract? TransformContract(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol type)
        {
            return null;
        }

        var attr = ctx.Attributes.FirstOrDefault();
        if (attr is null || attr.ConstructorArguments.Length < 2)
        {
            return null;
        }

        var jobNamespace = attr.ConstructorArguments[0].Value as string ?? "";
        var jobName = attr.ConstructorArguments[1].Value as string ?? "";
        string? explicitFormat = null;
        ITypeSymbol? resultType = null;
        string? explicitResultFormat = null;

        foreach (var named in attr.NamedArguments)
        {
            switch (named.Key)
            {
                case "Format":
                    explicitFormat = named.Value.Value as string;
                    break;
                case "ResultType":
                    resultType = named.Value.Value as ITypeSymbol;
                    break;
                case "ResultFormat":
                    explicitResultFormat = named.Value.Value as string;
                    break;
            }
        }

        var location = LocationInfo.From(type.Locations.FirstOrDefault() ?? Location.None);
        var inputFormat = explicitFormat ?? InferPayloadFormatName(type, isInput: true);
        var resultFormat = resultType is null ? null : explicitResultFormat ?? InferPayloadFormatName(resultType, isInput: false);

        return new DiscoveredContract(
            InputTypeDisplay: DisplayName(type),
            InputTypeShortName: type.Name,
            InputTypeReadable: type.ToDisplayString(),
            IsGeneric: type.IsGenericType || HasGenericContainer(type),
            IsReachable: IsReachable(type),
            JobNamespace: jobNamespace,
            JobName: jobName,
            InputFormatName: inputFormat,
            ResultTypeDisplay: resultType is null ? null : DisplayName(resultType),
            ResultFormatName: resultFormat,
            ResultFormatWithoutResultType: explicitResultFormat is not null && resultType is null,
            Location: location
        );
    }

    private static void Emit(
        SourceProductionContext spc,
        ImmutableArray<DiscoveredContract> contracts,
        ImmutableArray<CustomFormatInfo> customFormats,
        string rootNamespace,
        bool isFramework
    )
    {
        if (contracts.IsDefaultOrEmpty)
        {
            return;
        }

        var customFormatById = new Dictionary<string, byte>(StringComparer.Ordinal);
        foreach (var format in customFormats)
        {
            if (
                format.Id >= 128
                && format.ImplementsSerializer
                && KebabName.IsValid(format.Name, maxLength: 64, allowSystemPrefix: false)
                && !BuiltinFormatNames.Contains(format.Name)
            )
            {
                customFormatById[format.Name] = format.Id;
            }
        }

        var validFormatNames = new HashSet<string>(BuiltinFormatNames, StringComparer.Ordinal);
        foreach (var name in customFormatById.Keys)
        {
            validFormatNames.Add(name);
        }

        var valid = new List<DiscoveredContract>();
        foreach (var contract in contracts)
        {
            var location = contract.Location.ToLocation();
            var ok = true;
            if (contract.IsGeneric)
            {
                spc.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.InvalidSignature,
                        location,
                        $"`[JobContract]` type `{contract.InputTypeReadable}` cannot be generic or nested in a generic type."
                    )
                );
                ok = false;
            }

            if (!contract.IsReachable)
            {
                spc.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.InvalidSignature,
                        location,
                        $"`[JobContract]` type `{contract.InputTypeReadable}` must be public or internal so the generated initializer can reference it."
                    )
                );
                ok = false;
            }

            if (!KebabName.IsValid(contract.JobNamespace, maxLength: 64, allowSystemPrefix: false))
            {
                spc.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.InvalidNamespace,
                        location,
                        $"`[JobContract]` namespace `{contract.JobNamespace}` on `{contract.InputTypeShortName}` is not a valid job namespace (lowercase dotted kebab-case, max 64 characters, `sys` reserved)."
                    )
                );
                ok = false;
            }

            if (!KebabName.IsValid(contract.JobName, maxLength: 128, allowSystemPrefix: isFramework))
            {
                spc.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.InvalidName,
                        location,
                        $"`[JobContract]` job name `{contract.JobName}` on `{contract.InputTypeShortName}` is not a valid job name (lowercase dotted kebab-case, max 128 characters)."
                    )
                );
                ok = false;
            }

            if (!validFormatNames.Contains(contract.InputFormatName))
            {
                spc.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.InvalidPayloadFormatUsage,
                        location,
                        $"`[JobContract]` on `{contract.InputTypeShortName}` references unknown payload format `{contract.InputFormatName}`."
                    )
                );
                ok = false;
            }

            if (contract.ResultFormatWithoutResultType)
            {
                spc.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.InvalidPayloadFormatUsage,
                        location,
                        $"`[JobContract]` on `{contract.InputTypeShortName}` sets `ResultFormat` without setting `ResultType`."
                    )
                );
                ok = false;
            }
            else if (contract.ResultFormatName is { } rf && !validFormatNames.Contains(rf))
            {
                spc.ReportDiagnostic(
                    Diagnostic.Create(
                        ManifestDiagnostics.InvalidPayloadFormatUsage,
                        location,
                        $"`[JobContract]` on `{contract.InputTypeShortName}` references unknown result payload format `{rf}`."
                    )
                );
                ok = false;
            }

            if (ok)
            {
                valid.Add(contract);
            }
        }

        if (valid.Count == 0)
        {
            return;
        }

        var ordered = valid
            .OrderBy(c => c.JobNamespace, StringComparer.Ordinal)
            .ThenBy(c => c.JobName, StringComparer.Ordinal)
            .ThenBy(c => c.InputTypeDisplay, StringComparer.Ordinal)
            .ToArray();

        var sb = new StringBuilder();
        GeneratorText.AutoGeneratedHeader(sb);
        sb.AppendLine();
        sb.AppendLine($"namespace {NamespaceName(rootNamespace)};");
        sb.AppendLine();
        sb.AppendLine("file static class GeneratedJobContractRegistration");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("    internal static void Register()");
        sb.AppendLine("    {");
        foreach (var c in ordered)
        {
            var inputTypeExpr = $"typeof({c.InputTypeDisplay})";
            var nsLiteral = FormatString(c.JobNamespace);
            var jobLiteral = FormatString(c.JobName);
            var inputFmt = PayloadFormatExpression(c.InputFormatName, customFormatById);
            if (c.ResultTypeDisplay is null)
            {
                sb.AppendLine(
                    $"        global::Acta.JobManifestRegistry.RegisterContract({inputTypeExpr}, {nsLiteral}, {jobLiteral}, {inputFmt});"
                );
            }
            else
            {
                var resultTypeExpr = $"typeof({c.ResultTypeDisplay})";
                var resultFmt = PayloadFormatExpression(c.ResultFormatName!, customFormatById);
                sb.AppendLine(
                    $"        global::Acta.JobManifestRegistry.RegisterContract({inputTypeExpr}, {nsLiteral}, {jobLiteral}, {inputFmt}, {resultTypeExpr}, {resultFmt});"
                );
            }
        }
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("ActaJobContracts.g.cs", sb.ToString());
    }

    private static bool HasGenericContainer(INamedTypeSymbol type)
    {
        for (var container = type.ContainingType; container is not null; container = container.ContainingType)
        {
            if (container.IsGenericType)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsReachable(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
            {
                return false;
            }
        }
        return true;
    }

    private readonly record struct CustomFormatInfo(byte Id, string Name, bool ImplementsSerializer);

    private sealed record DiscoveredContract(
        string InputTypeDisplay,
        string InputTypeShortName,
        string InputTypeReadable,
        bool IsGeneric,
        bool IsReachable,
        string JobNamespace,
        string JobName,
        string InputFormatName,
        string? ResultTypeDisplay,
        string? ResultFormatName,
        bool ResultFormatWithoutResultType,
        LocationInfo Location
    );
}
