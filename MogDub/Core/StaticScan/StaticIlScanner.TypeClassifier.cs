using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MogDub.Models;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace MogDub.Core;

public static partial class StaticIlScanner
{
    private const string ImU8StringFullName = "Dalamud.Bindings.ImGui.ImU8String";
    private const string SeStringFullName = "Dalamud.Game.Text.SeStringHandling.SeString";
    private const string ReadOnlySeStringFullName = "Lumina.Text.ReadOnly.ReadOnlySeString";
    private const string ReadOnlySeStringSpanFullName = "Lumina.Text.ReadOnly.ReadOnlySeStringSpan";
    private const string TextPayloadFullName = "Dalamud.Game.Text.SeStringHandling.Payloads.TextPayload";
    private const string PayloadFullName = "Dalamud.Game.Text.SeStringHandling.Payload";
    private const string DalamudSeStringBuilderFullName = "Dalamud.Game.Text.SeStringHandling.SeStringBuilder";
    private const string LuminaSeStringBuilderFullName = "Lumina.Text.SeStringBuilder";
    private const string LuminaSeStringInterpolatedStringHandlerFullName = "Lumina.Text.SeStringBuilder/SeStringInterpolatedStringHandler";
    private const string SeStringExtensionsFullName = "Dalamud.Utility.SeStringExtensions";
    private const string IDtrBarEntryFullName = "Dalamud.Game.Gui.Dtr.IDtrBarEntry";
    private const string DtrBarEntryFullName = "Dalamud.Game.Gui.Dtr.DtrBarEntry";
    private const string IDtrBarFullName = "Dalamud.Plugin.Services.IDtrBar";
    private const string DtrBarFullName = "Dalamud.Game.Gui.Dtr.DtrBar";
    private const string IMenuItemFullName = "Dalamud.Game.Gui.ContextMenu.IMenuItem";
    private const string MenuItemFullName = "Dalamud.Game.Gui.ContextMenu.MenuItem";
    private const string IMenuItemClickedArgsFullName = "Dalamud.Game.Gui.ContextMenu.IMenuItemClickedArgs";
    private const string MenuItemClickedArgsFullName = "Dalamud.Game.Gui.ContextMenu.MenuItemClickedArgs";

    private static readonly HashSet<string> StringTransformMethodNames = new(StringComparer.Ordinal)
    {
        "Trim",
        "TrimStart",
        "TrimEnd",
        "Substring",
        "Replace",
        "ToUpper",
        "ToLower",
        "ToUpperInvariant",
        "ToLowerInvariant",
        "PadLeft",
        "PadRight",
        "Normalize",
        "Remove",
        "Insert",
    };

    private static readonly HashSet<string> SafeLiteralPreservingStringTransforms = new(StringComparer.Ordinal)
    {
        "Trim",
        "TrimStart",
        "TrimEnd",
        "ToUpper",
        "ToLower",
        "ToUpperInvariant",
        "ToLowerInvariant",
        "Normalize",
    };


    private static readonly HashSet<string> NumericTypeFullNames = new(StringComparer.Ordinal)
    {
        "System.Byte",
        "System.SByte",
        "System.Int16",
        "System.UInt16",
        "System.Int32",
        "System.UInt32",
        "System.Int64",
        "System.UInt64",
        "System.Single",
        "System.Double",
        "System.Decimal",
        "System.IntPtr",
        "System.UIntPtr",
    };

    [GeneratedRegex(@"^([DFGNRdfgnr]\d*|0+(?:\.0+)?|#+(?:,#+)*(?:\.[#0]+)?)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericFormatSpecRegex();

    [GeneratedRegex(@"^[XxCcPp]\d*$", RegexOptions.CultureInvariant)]
    private static partial Regex NonDecimalNumericFormatSpecRegex();


    private static bool IsStringType(TypeReference? type)
        => type is not null && type.FullName.Equals("System.String", StringComparison.Ordinal);

    private static bool IsUiTextType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        var fullName = type.FullName;
        return fullName.Equals("System.String", StringComparison.Ordinal) ||
               fullName.Equals(ImU8StringFullName, StringComparison.Ordinal) ||
               fullName.Equals(SeStringFullName, StringComparison.Ordinal) ||
               fullName.Equals(ReadOnlySeStringFullName, StringComparison.Ordinal);
    }

    private static TypeReference? UnwrapTypeModifiers(TypeReference? type)
    {
        while (type is ByReferenceType or OptionalModifierType or RequiredModifierType)
        {
            type = ((TypeSpecification)type).ElementType;
        }

        return type;
    }

    private static bool IsSeStringType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        var fullName = type.FullName;
        return fullName.Equals(SeStringFullName, StringComparison.Ordinal) ||
               fullName.Equals(ReadOnlySeStringFullName, StringComparison.Ordinal);
    }

    private static bool IsReadOnlySeStringSpanType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        return type is not null && type.FullName.Equals(ReadOnlySeStringSpanFullName, StringComparison.Ordinal);
    }

    private static bool IsSeStringBuilderTypeName(string fullName)
        => fullName.Equals(DalamudSeStringBuilderFullName, StringComparison.Ordinal) ||
           fullName.Equals(LuminaSeStringBuilderFullName, StringComparison.Ordinal);

    private static bool IsSeStringBuilderType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        return type is not null && IsSeStringBuilderTypeName(type.FullName);
    }

    private static bool IsSeStringInterpolatedStringHandlerTypeName(string fullName)
        => fullName.Equals(LuminaSeStringInterpolatedStringHandlerFullName, StringComparison.Ordinal) ||
           fullName.EndsWith("/SeStringInterpolatedStringHandler", StringComparison.Ordinal) ||
           fullName.EndsWith("+SeStringInterpolatedStringHandler", StringComparison.Ordinal);

    private static bool IsSeStringInterpolatedStringHandlerType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        return type is not null && IsSeStringInterpolatedStringHandlerTypeName(type.FullName);
    }

    private static bool IsPayloadType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        var fullName = type.FullName;
        return fullName.Equals(PayloadFullName, StringComparison.Ordinal) ||
               fullName.Equals(TextPayloadFullName, StringComparison.Ordinal) ||
               fullName.StartsWith("Dalamud.Game.Text.SeStringHandling.Payloads.", StringComparison.Ordinal);
    }

    private static bool IsPayloadCollectionType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        if (type is ArrayType at)
        {
            return IsPayloadType(at.ElementType);
        }

        if (type is GenericInstanceType git && git.GenericArguments.Count == 1)
        {
            return IsPayloadType(git.GenericArguments[0]);
        }

        return false;
    }

    private static bool IsCharSpanType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is GenericInstanceType git &&
            git.GenericArguments.Count == 1 &&
            git.GenericArguments[0].FullName.Equals("System.Char", StringComparison.Ordinal))
        {
            var elemName = git.ElementType.FullName;
            return elemName.Equals("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Span`1", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsUiTextCollectionType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        if (type is ArrayType at)
        {
            return IsUiTextType(at.ElementType);
        }

        if (type is GenericInstanceType git && git.GenericArguments.Count == 1 && IsUiTextType(git.GenericArguments[0]))
        {
            var elemName = git.ElementType.FullName;
            return elemName.Equals("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Span`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Collections.Generic.IReadOnlyList`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Collections.Generic.IList`1", StringComparison.Ordinal) ||
                   elemName.Equals("System.Collections.Generic.List`1", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool IsSpanOrListTypeName(string declaringFullName)
        => declaringFullName.StartsWith("System.ReadOnlySpan`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Span`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IReadOnlyList`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IList`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.List`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IEnumerable`1", StringComparison.Ordinal) ||
           declaringFullName.StartsWith("System.Collections.Generic.IEnumerator`1", StringComparison.Ordinal);

    private static bool IsFuncReturningUiText(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is not GenericInstanceType git || git.GenericArguments.Count == 0)
        {
            return false;
        }

        return git.ElementType.FullName.StartsWith("System.Func`", StringComparison.Ordinal) &&
               IsUiTextType(git.GenericArguments[^1]);
    }

    private static bool IsNumericType(TypeReference? type)
    {
        type = UnwrapTypeModifiers(type);
        if (type is null)
        {
            return false;
        }

        if (type is GenericInstanceType git &&
            git.ElementType.FullName.Equals("System.Nullable`1", StringComparison.Ordinal) &&
            git.GenericArguments.Count == 1)
        {
            type = git.GenericArguments[0];
        }

        return IsNumericTypeName(type.FullName);
    }

    private static bool IsNumericTypeName(string fullName)
        => NumericTypeFullNames.Contains(fullName);

    private static bool IsNumericEvalValue(EvalValue? val)
        => val switch
        {
            UnknownValue uv => uv.IsNumeric,
            ArgRefValue av => av.IsNumeric,
            _ => false,
        };

    private static bool IsNumericFormatSpecifier(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        return NumericFormatSpecRegex().IsMatch(format.Trim());
    }

    private static bool IsNonDecimalNumericFormatSpecifier(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        return NonDecimalNumericFormatSpecRegex().IsMatch(format.Trim());
    }
}
