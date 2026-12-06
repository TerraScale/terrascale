using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace TerraScale.Sdk.Generators;

internal static class SymbolFacts
{
    public const string SdkNamespace = "TerraScale.Sdk";
    public const string JsonNamespace = "System.Text.Json";
    public const string JsonNodesNamespace = "System.Text.Json.Nodes";
    public const string JsonSerializationNamespace = "System.Text.Json.Serialization";
    public const string GenericCollectionsNamespace = "System.Collections.Generic";
    public const string ImmutableCollectionsNamespace = "System.Collections.Immutable";

    public static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static readonly SymbolDisplayFormat KeyFormat = SymbolDisplayFormat.FullyQualifiedFormat;

    public static string NamespaceOf(ISymbol symbol) =>
        symbol.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;

    public static bool Is(ITypeSymbol? type, string ns, string metadataName) =>
        type is INamedTypeSymbol named
        && named.ContainingType is null
        && string.Equals(named.MetadataName, metadataName, StringComparison.Ordinal)
        && string.Equals(NamespaceOf(named), ns, StringComparison.Ordinal);

    public static bool IsDefinition(INamedTypeSymbol type, string ns, string metadataName) =>
        Is(type.OriginalDefinition, ns, metadataName);

    public static string RootNamespace(ITypeSymbol type)
    {
        var ns = type.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
        {
            return string.Empty;
        }

        while (ns.ContainingNamespace is { IsGlobalNamespace: false } parent)
        {
            ns = parent;
        }

        return ns.Name;
    }

    public static AttributeData? FindAttribute(ISymbol symbol, string ns, string metadataName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (Is(attribute.AttributeClass, ns, metadataName))
            {
                return attribute;
            }
        }

        return null;
    }

    public static bool HasAttribute(ISymbol symbol, string ns, string metadataName) =>
        FindAttribute(symbol, ns, metadataName) is not null;

    public static AttributeData? FindAttributeDerivedFrom(ISymbol symbol, string ns, string metadataName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            for (var current = attribute.AttributeClass; current is not null; current = current.BaseType)
            {
                if (Is(current, ns, metadataName))
                {
                    return attribute;
                }
            }
        }

        return null;
    }

    public static string? StringArgument(AttributeData? attribute) =>
        attribute is { ConstructorArguments.Length: > 0 } && attribute.ConstructorArguments[0].Value is string value ? value : null;

    public static bool ContainsTypeParameter(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => ContainsTypeParameter(array.ElementType),
        IPointerTypeSymbol pointer => ContainsTypeParameter(pointer.PointedAtType),
        INamedTypeSymbol named => named.TypeArguments.Any(ContainsTypeParameter)
            || (named.ContainingType is { } containing && ContainsTypeParameter(containing)),
        _ => false,
    };

    public static bool IsNullable(ITypeSymbol type) =>
        !type.IsValueType || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;

    public static string Identifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    public static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    public static bool IsWellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var current = value[i];
            if (char.IsHighSurrogate(current))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(current))
            {
                return false;
            }
        }

        return true;
    }

    public static string CamelCase(string name)
    {
        if (name.Length == 0 || !char.IsUpper(name[0]))
        {
            return name;
        }

        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }

            var hasNext = i + 1 < chars.Length;
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                if (chars[i + 1] == ' ')
                {
                    chars[i] = char.ToLowerInvariant(chars[i]);
                }

                break;
            }

            chars[i] = char.ToLowerInvariant(chars[i]);
        }

        return new string(chars);
    }

    public static string SafeName(string key)
    {
        var text = key.StartsWith("global::", StringComparison.Ordinal) ? key.Substring("global::".Length) : key;
        var builder = new StringBuilder(text.Length);
        var lastUnderscore = false;
        foreach (var current in text)
        {
            if (current is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                builder.Append(current);
                lastUnderscore = false;
            }
            else if (!lastUnderscore)
            {
                builder.Append('_');
                lastUnderscore = true;
            }
        }

        return builder.ToString().TrimEnd('_');
    }

    public static string DisplayKey(string key) =>
        key.StartsWith("global::", StringComparison.Ordinal) ? key.Substring("global::".Length) : key;

    public static string DefaultValue(IParameterSymbol parameter)
    {
        if (!parameter.HasExplicitDefaultValue || parameter.ExplicitDefaultValue is not { } value)
        {
            return "default!";
        }

        var type = parameter.Type;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            type = nullable.TypeArguments[0];
        }

        var literal = PrimitiveLiteral(value);
        if (literal is null)
        {
            return "default!";
        }

        return type.TypeKind == TypeKind.Enum || value is not (bool or string or char)
            ? "((" + type.ToDisplayString(KeyFormat) + ")(" + literal + "))"
            : literal;
    }

    private static string? PrimitiveLiteral(object value) => value switch
    {
        bool flag => flag ? "true" : "false",
        string text => Literal(text),
        char character => SymbolDisplay.FormatLiteral(character, quote: true),
        double number => DoubleLiteral(number),
        float number => FloatLiteral(number),
        decimal number => number.ToString(CultureInfo.InvariantCulture) + "M",
        long number => number.ToString(CultureInfo.InvariantCulture) + "L",
        ulong number => number.ToString(CultureInfo.InvariantCulture) + "UL",
        uint number => number.ToString(CultureInfo.InvariantCulture) + "U",
        int number => number.ToString(CultureInfo.InvariantCulture),
        short number => number.ToString(CultureInfo.InvariantCulture),
        ushort number => number.ToString(CultureInfo.InvariantCulture),
        byte number => number.ToString(CultureInfo.InvariantCulture),
        sbyte number => number.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    private static string DoubleLiteral(double number)
    {
        if (double.IsNaN(number))
        {
            return "double.NaN";
        }

        if (double.IsPositiveInfinity(number))
        {
            return "double.PositiveInfinity";
        }

        return double.IsNegativeInfinity(number)
            ? "double.NegativeInfinity"
            : number.ToString("R", CultureInfo.InvariantCulture) + "D";
    }

    private static string FloatLiteral(float number)
    {
        if (float.IsNaN(number))
        {
            return "float.NaN";
        }

        if (float.IsPositiveInfinity(number))
        {
            return "float.PositiveInfinity";
        }

        return float.IsNegativeInfinity(number)
            ? "float.NegativeInfinity"
            : number.ToString("R", CultureInfo.InvariantCulture) + "F";
    }
}
