using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Acta.Generators;

/// <summary>The text of a durable name argument as the source fixes it, each interpolation hole a marker character.</summary>
internal static class DurableNameTemplate
{
    /// <summary>Stands for an interpolation hole: any text.</summary>
    public const char Hole = '\u0001';

    /// <summary>
    /// Stands for a hole of an integral type with no format or alignment, whose text starts with a digit or <c>-</c>.
    /// Non-negative values start with a digit and pass relaxed durable name segments; negative values fail at run time.
    /// </summary>
    public const char NumberHole = '\u0002';

    /// <summary>The name's text with each interpolation hole as a marker, or null when none of it is known.</summary>
    public static string? Read(IOperation value)
    {
        while (value is IConversionOperation conversion)
        {
            value = conversion.Operand;
        }

        if (value.ConstantValue is { HasValue: true, Value: string constant })
        {
            return constant;
        }

        if (value is not IInterpolatedStringOperation interpolated)
        {
            return null;
        }

        var text = new StringBuilder();
        foreach (var part in interpolated.Parts)
        {
            text.Append(
                part switch
                {
                    IInterpolatedStringTextOperation { Text.ConstantValue.Value: string literal } => literal,
                    IInterpolationOperation { Expression.Type.SpecialType: var type, FormatString: null, Alignment: null }
                        when IsIntegral(type) => NumberHole.ToString(),
                    _ => Hole.ToString(),
                }
            );
        }

        return text.ToString();
    }

    /// <summary>The name's text when the source fixes all of it, or null when it has a hole or none of it is known.</summary>
    public static string? ReadFixed(IOperation value) =>
        Read(value) is { } text && text.IndexOf(Hole) < 0 && text.IndexOf(NumberHole) < 0 ? text : null;

    private static bool IsIntegral(SpecialType type) =>
        type
            is SpecialType.System_Byte
                or SpecialType.System_SByte
                or SpecialType.System_Int16
                or SpecialType.System_UInt16
                or SpecialType.System_Int32
                or SpecialType.System_UInt32
                or SpecialType.System_Int64
                or SpecialType.System_UInt64;
}
