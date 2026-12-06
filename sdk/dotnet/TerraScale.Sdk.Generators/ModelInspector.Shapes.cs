using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TerraScale.Sdk.Generators;

internal sealed partial class ModelInspector
{
    private bool TryClassify(ITypeSymbol type, bool stringEnum, out TypeShape shape, out string problem)
    {
        shape = null!;
        problem = string.Empty;
        var typeName = type.ToDisplayString(SymbolFacts.TypeFormat);
        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1)
            {
                problem = "has multi-dimensional array type '" + typeName + "', which is not supported";
                return false;
            }

            if (array.ElementType.SpecialType == SpecialType.System_Byte)
            {
                shape = new TypeShape(ShapeKind.Bytes, typeName, false, null, null, null);
                return true;
            }

            return TryCollection(ShapeKind.Array, typeName, false, array.ElementType, out shape, out problem);
        }

        if (type is not INamedTypeSymbol named || type.TypeKind == TypeKind.Error)
        {
            problem = "has type '" + typeName + "', which is not supported";
            return false;
        }

        if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            if (!TryClassify(named.TypeArguments[0], stringEnum, out var inner, out problem))
            {
                return false;
            }

            shape = new TypeShape(ShapeKind.Nullable, typeName, true, inner, null, null);
            return true;
        }

        if (named.TypeKind == TypeKind.Enum)
        {
            return TryEnum(named, typeName, stringEnum, out shape, out problem);
        }

        if (Primitive(named) is { } kind)
        {
            shape = new TypeShape(kind, typeName, named.IsValueType, null, null, null);
            return true;
        }

        if (named.IsGenericType && TryGeneric(named, typeName, out shape, out problem))
        {
            return true;
        }

        if (problem.Length > 0)
        {
            return false;
        }

        if (IsUserObjectType(named, sdkAssembly))
        {
            if (!Analyze(named, isRoot: false))
            {
                problem = "references type '" + named.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString() + "', which is not supported by the generated codec";
                return false;
            }

            shape = new TypeShape(ShapeKind.Object, typeName, named.IsValueType, null, named.ToDisplayString(SymbolFacts.KeyFormat), null);
            return true;
        }

        problem = "has type '" + named.ToDisplayString() + "', which is not supported";
        return false;
    }

    private static ShapeKind? Primitive(INamedTypeSymbol type)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                return ShapeKind.String;
            case SpecialType.System_Boolean:
                return ShapeKind.Boolean;
            case SpecialType.System_Byte:
                return ShapeKind.Byte;
            case SpecialType.System_SByte:
                return ShapeKind.SByte;
            case SpecialType.System_Int16:
                return ShapeKind.Int16;
            case SpecialType.System_UInt16:
                return ShapeKind.UInt16;
            case SpecialType.System_Int32:
                return ShapeKind.Int32;
            case SpecialType.System_UInt32:
                return ShapeKind.UInt32;
            case SpecialType.System_Int64:
                return ShapeKind.Int64;
            case SpecialType.System_UInt64:
                return ShapeKind.UInt64;
            case SpecialType.System_Single:
                return ShapeKind.Single;
            case SpecialType.System_Double:
                return ShapeKind.Double;
            case SpecialType.System_Decimal:
                return ShapeKind.Decimal;
            case SpecialType.System_Char:
                return ShapeKind.Char;
            case SpecialType.System_DateTime:
                return ShapeKind.DateTime;
            case SpecialType.None:
                break;
            default:
                return null;
        }

        if (type.ContainingType is not null)
        {
            return null;
        }

        var ns = SymbolFacts.NamespaceOf(type);
        return ns switch
        {
            "System" => type.MetadataName switch
            {
                "DateTimeOffset" => ShapeKind.DateTimeOffset,
                "DateOnly" => ShapeKind.DateOnly,
                "TimeOnly" => ShapeKind.TimeOnly,
                "TimeSpan" => ShapeKind.TimeSpan,
                "Guid" => ShapeKind.Guid,
                "Uri" => ShapeKind.Uri,
                _ => null,
            },
            SymbolFacts.JsonNamespace when string.Equals(type.MetadataName, "JsonElement", StringComparison.Ordinal) => ShapeKind.JsonElement,
            SymbolFacts.JsonNodesNamespace => type.MetadataName switch
            {
                "JsonNode" => ShapeKind.JsonNode,
                "JsonObject" => ShapeKind.JsonObject,
                "JsonArray" => ShapeKind.JsonArray,
                _ => null,
            },
            _ => null,
        };
    }

    private bool TryGeneric(INamedTypeSymbol type, string typeName, out TypeShape shape, out string problem)
    {
        shape = null!;
        problem = string.Empty;
        var definition = type.OriginalDefinition;
        var arguments = type.TypeArguments;
        switch (definition.SpecialType)
        {
            case SpecialType.System_Collections_Generic_IEnumerable_T:
            case SpecialType.System_Collections_Generic_IList_T:
            case SpecialType.System_Collections_Generic_ICollection_T:
            case SpecialType.System_Collections_Generic_IReadOnlyList_T:
            case SpecialType.System_Collections_Generic_IReadOnlyCollection_T:
                return TryCollection(ShapeKind.List, typeName, false, arguments[0], out shape, out problem);
        }

        if (definition.ContainingType is not null)
        {
            return false;
        }

        var ns = SymbolFacts.NamespaceOf(definition);
        if (string.Equals(ns, SymbolFacts.GenericCollectionsNamespace, StringComparison.Ordinal))
        {
            switch (definition.MetadataName)
            {
                case "List`1":
                    return TryCollection(ShapeKind.List, typeName, false, arguments[0], out shape, out problem);
                case "HashSet`1":
                case "ISet`1":
                case "IReadOnlySet`1":
                    return TryCollection(ShapeKind.HashSet, typeName, false, arguments[0], out shape, out problem);
                case "Dictionary`2":
                case "IDictionary`2":
                case "IReadOnlyDictionary`2":
                    if (arguments[0].SpecialType != SpecialType.System_String)
                    {
                        problem = "has dictionary type '" + type.ToDisplayString() + "' whose key is not string, which is not supported";
                        return false;
                    }

                    return TryCollection(ShapeKind.Dictionary, typeName, false, arguments[1], out shape, out problem);
            }
        }
        else if (string.Equals(ns, SymbolFacts.ImmutableCollectionsNamespace, StringComparison.Ordinal)
            && string.Equals(definition.MetadataName, "ImmutableArray`1", StringComparison.Ordinal))
        {
            return TryCollection(ShapeKind.ImmutableArray, typeName, true, arguments[0], out shape, out problem);
        }

        return false;
    }

    private bool TryCollection(ShapeKind kind, string typeName, bool isValueType, ITypeSymbol elementType, out TypeShape shape, out string problem)
    {
        if (!TryClassify(elementType, false, out var element, out problem))
        {
            shape = null!;
            return false;
        }

        shape = new TypeShape(kind, typeName, isValueType, element, null, null);
        return true;
    }

    private static bool TryEnum(INamedTypeSymbol type, string typeName, bool stringEnum, out TypeShape shape, out string problem)
    {
        shape = null!;
        problem = string.Empty;
        var asString = stringEnum;
        if (SymbolFacts.FindAttributeDerivedFrom(type, SymbolFacts.JsonSerializationNamespace, "JsonConverterAttribute") is { } converter)
        {
            if (!IsStringEnumConverter(converter))
            {
                problem = "has enum type '" + type.ToDisplayString() + "' with a custom [JsonConverter], which is not supported";
                return false;
            }

            asString = true;
        }

        var underlying = type.EnumUnderlyingType?.SpecialType ?? SpecialType.System_Int32;
        var isUnsigned = underlying is SpecialType.System_Byte or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64;
        var members = new List<EnumMemberModel>();
        foreach (var member in type.GetMembers())
        {
            if (member is not IFieldSymbol { HasConstantValue: true, IsStatic: true } constant || constant.ConstantValue is null)
            {
                continue;
            }

            var jsonName = SymbolFacts.StringArgument(SymbolFacts.FindAttribute(constant, SymbolFacts.JsonSerializationNamespace, "JsonStringEnumMemberNameAttribute")) ?? constant.Name;
            if (!SymbolFacts.IsWellFormed(jsonName))
            {
                problem = "has enum member '" + constant.Name + "' whose JSON name is not valid UTF-16";
                return false;
            }

            members.Add(new EnumMemberModel(
                SymbolFacts.Identifier(constant.Name),
                jsonName,
                Convert.ToString(constant.ConstantValue, CultureInfo.InvariantCulture) ?? "0"));
        }

        shape = new TypeShape(
            ShapeKind.Enum,
            typeName,
            true,
            null,
            null,
            new EnumShape(isUnsigned, asString, SymbolFacts.HasAttribute(type, "System", "FlagsAttribute"), EquatableArray.From(members)));
        return true;
    }

    private static bool MayHaveInitializer(ISymbol member, CancellationToken cancellationToken)
    {
        if (member.DeclaringSyntaxReferences.IsEmpty)
        {
            return true;
        }

        foreach (var reference in member.DeclaringSyntaxReferences)
        {
            switch (reference.GetSyntax(cancellationToken))
            {
                case PropertyDeclarationSyntax property:
                    if (property.Initializer is not null || !IsAutoProperty(property))
                    {
                        return true;
                    }

                    break;
                case VariableDeclaratorSyntax { Initializer: not null }:
                    return true;
                case ParameterSyntax:
                case VariableDeclaratorSyntax:
                    break;
                default:
                    return true;
            }
        }

        return false;
    }

    private static bool IsAutoProperty(PropertyDeclarationSyntax property) =>
        property.ExpressionBody is null
        && property.AccessorList is { } accessors
        && accessors.Accessors.All(static accessor => accessor.Body is null && accessor.ExpressionBody is null);
}
