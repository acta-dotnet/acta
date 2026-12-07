using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using static Acta.Generators.ManifestSourceWriter;

namespace Acta.Generators;

/// <summary>
/// Emits AOT-safe <c>JsonConverter&lt;TArgs&gt;</c> codecs and module-initializer registrations for generated
/// multi-parameter <c>*Args</c> records so multi-parameter <c>[Job]</c> handlers work under Native AOT without reflection.
/// Each parameter resolves its own <c>JsonTypeInfo&lt;TParam&gt;</c> from the configured <c>JsonSerializerOptions</c>.
/// </summary>
internal static class ArgsJsonWriter
{
    internal static void EmitParameterTypesLine(StringBuilder sb, DiscoveredJob j)
    {
        if (!j.TakesArguments || j.InputPayloadFormatName != "json")
        {
            return;
        }

        var types = j.InputParameters.Select(p => $"typeof({UnwrappedTypeName(p.Type)})").Distinct();
        sb.AppendLine(
            $"                    InputParameterTypes = global::System.Collections.Immutable.ImmutableArray.Create<global::System.Type>({string.Join(", ", types)}),"
        );
    }

    internal static void EmitCodecs(StringBuilder sb, IReadOnlyList<(DiscoveredJob Job, string Name, string Suffix)> jsonArgs)
    {
        if (jsonArgs.Count == 0)
        {
            return;
        }

        sb.AppendLine();
        sb.AppendLine("file static class GeneratedArgsJsonRegistration");
        sb.AppendLine("{");
        sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
        sb.AppendLine("    internal static void Register()");
        sb.AppendLine("    {");
        foreach (var (job, _, suffix) in jsonArgs)
        {
            var argsType = job.ArgumentsTypeName!;
            sb.AppendLine(
                $"        global::Acta.GeneratedJsonMetadata.Register<{argsType}>(static options => global::System.Text.Json.Serialization.Metadata.JsonMetadataServices.CreateValueInfo<{argsType}>(options, new ArgsJsonConverter_{suffix}()));"
            );
        }
        sb.AppendLine("    }");
        sb.AppendLine("}");

        foreach (var (job, _, suffix) in jsonArgs)
        {
            EmitConverter(sb, job, suffix);
        }
    }

    private static void EmitConverter(StringBuilder sb, DiscoveredJob job, string suffix)
    {
        var argsType = job.ArgumentsTypeName!;
        sb.AppendLine();
        sb.AppendLine("#pragma warning disable CS8619, CS8620");
        sb.AppendLine($"file sealed class ArgsJsonConverter_{suffix} : global::System.Text.Json.Serialization.JsonConverter<{argsType}>");
        sb.AppendLine("{");
        sb.AppendLine(
            $"    public override {argsType}? Read(ref global::System.Text.Json.Utf8JsonReader reader, global::System.Type typeToConvert, global::System.Text.Json.JsonSerializerOptions options)"
        );
        sb.AppendLine("    {");
        sb.AppendLine("        if (reader.TokenType == global::System.Text.Json.JsonTokenType.Null)");
        sb.AppendLine("        {");
        sb.AppendLine("            return null;");
        sb.AppendLine("        }");
        sb.AppendLine("        if (reader.TokenType != global::System.Text.Json.JsonTokenType.StartObject)");
        sb.AppendLine("        {");
        sb.AppendLine("            throw new global::System.Text.Json.JsonException(\"Expected JSON object.\");");
        sb.AppendLine("        }");

        for (var k = 0; k < job.InputParameters.Length; k++)
        {
            var p = job.InputParameters[k];
            sb.AppendLine($"        {ArgumentTypeName(p.Type)} arg_{k} = default!;");
        }

        sb.AppendLine(
            "        var comparison = options.PropertyNameCaseInsensitive ? global::System.StringComparison.OrdinalIgnoreCase : global::System.StringComparison.Ordinal;"
        );
        sb.AppendLine("        while (reader.Read())");
        sb.AppendLine("        {");
        sb.AppendLine("            if (reader.TokenType == global::System.Text.Json.JsonTokenType.EndObject)");
        sb.AppendLine("            {");
        var ctorArgs = string.Join(", ", Enumerable.Range(0, job.InputParameters.Length).Select(k => $"arg_{k}"));
        sb.AppendLine($"                return new {argsType}({ctorArgs});");
        sb.AppendLine("            }");
        sb.AppendLine("            if (reader.TokenType != global::System.Text.Json.JsonTokenType.PropertyName)");
        sb.AppendLine("            {");
        sb.AppendLine("                throw new global::System.Text.Json.JsonException(\"Expected JSON property name.\");");
        sb.AppendLine("            }");
        sb.AppendLine("            var propertyName = reader.GetString()!;");
        sb.AppendLine("            if (!reader.Read())");
        sb.AppendLine("            {");
        sb.AppendLine("                throw new global::System.Text.Json.JsonException(\"Unexpected end of JSON.\");");
        sb.AppendLine("            }");

        for (var k = 0; k < job.InputParameters.Length; k++)
        {
            var p = job.InputParameters[k];
            var rawLiteral = FormatString(p.Name);
            var branch = k == 0 ? "if" : "else if";
            sb.AppendLine(
                $"            {branch} (string.Equals(propertyName, options.PropertyNamingPolicy?.ConvertName({rawLiteral}) ?? {rawLiteral}, comparison) || (options.PropertyNameCaseInsensitive && string.Equals(propertyName, {rawLiteral}, global::System.StringComparison.OrdinalIgnoreCase)))"
            );
            sb.AppendLine("            {");
            var serType = UnwrappedTypeName(p.Type);
            if (AcceptsNull(p.Type))
            {
                sb.AppendLine(
                    $"                arg_{k} = reader.TokenType == global::System.Text.Json.JsonTokenType.Null ? default({ArgumentTypeName(p.Type)})! : global::System.Text.Json.JsonSerializer.Deserialize(ref reader, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{serType}>)options.GetTypeInfo(typeof({serType})))!;"
                );
            }
            else
            {
                sb.AppendLine(
                    $"                arg_{k} = global::System.Text.Json.JsonSerializer.Deserialize(ref reader, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{serType}>)options.GetTypeInfo(typeof({serType})));"
                );
            }
            sb.AppendLine("            }");
        }

        sb.AppendLine("            else");
        sb.AppendLine("            {");
        sb.AppendLine("                reader.Skip();");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("        throw new global::System.Text.Json.JsonException(\"Unexpected end of JSON.\");");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine(
            $"    public override void Write(global::System.Text.Json.Utf8JsonWriter writer, {argsType} value, global::System.Text.Json.JsonSerializerOptions options)"
        );
        sb.AppendLine("    {");
        sb.AppendLine("        writer.WriteStartObject();");
        for (var k = 0; k < job.InputParameters.Length; k++)
        {
            var p = job.InputParameters[k];
            var rawLiteral = FormatString(p.Name);
            var prop = GeneratorText.EscapeIdentifier(p.Name);
            var serType = UnwrappedTypeName(p.Type);
            sb.AppendLine($"        writer.WritePropertyName(options.PropertyNamingPolicy?.ConvertName({rawLiteral}) ?? {rawLiteral});");
            if (AcceptsNull(p.Type))
            {
                sb.AppendLine($"        if (value.{prop} is {{ }} v_{k})");
                sb.AppendLine("        {");
                sb.AppendLine(
                    $"            global::System.Text.Json.JsonSerializer.Serialize(writer, v_{k}, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{serType}>)options.GetTypeInfo(typeof({serType})));"
                );
                sb.AppendLine("        }");
                sb.AppendLine("        else");
                sb.AppendLine("        {");
                sb.AppendLine("            writer.WriteNullValue();");
                sb.AppendLine("        }");
            }
            else
            {
                sb.AppendLine(
                    $"        global::System.Text.Json.JsonSerializer.Serialize(writer, value.{prop}, (global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<{serType}>)options.GetTypeInfo(typeof({serType})));"
                );
            }
        }
        sb.AppendLine("        writer.WriteEndObject();");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine("#pragma warning restore CS8619, CS8620");
    }

    private static bool AcceptsNull(ITypeSymbol type) =>
        type.IsReferenceType || type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };

    private static string UnwrappedTypeName(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            return DisplayName(nullable.TypeArguments[0]);
        }

        return DisplayName(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
    }
}
