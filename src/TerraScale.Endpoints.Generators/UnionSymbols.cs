using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace TerraScale.Endpoints.Generators;

internal static class UnionSymbols
{
    public static bool IsUnion(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(static iface =>
            iface.Name == "IUnion" && iface.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices")
        || type.GetAttributes().Any(static attr =>
            attr.AttributeClass is { Name: "UnionAttribute" } cls
            && cls.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices");

    public static ImmutableArray<ITypeSymbol> CaseTypes(INamedTypeSymbol union)
    {
        var cases = ImmutableArray.CreateBuilder<ITypeSymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ctor in union.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility != Accessibility.Public
                || ctor.Parameters.Length != 1
                || SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, union))
            {
                continue;
            }

            var caseType = ctor.Parameters[0].Type;
            if (seen.Add(caseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))
            {
                cases.Add(caseType);
            }
        }

        return cases.ToImmutable();
    }
}
