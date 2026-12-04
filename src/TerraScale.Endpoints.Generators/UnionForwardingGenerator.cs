using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace TerraScale.Endpoints.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class UnionForwardingGenerator : IIncrementalGenerator
{
    private const string UnionFromType = "TerraScale.Endpoints.IUnionFrom`2";
    private const string UnionFrom = "global::TerraScale.Endpoints.IUnionFrom<";
    private const string Pick = "global::TerraScale.Endpoints.UnionForward.Pick<TDest, ";
    private const string ValueTaskOf = "global::System.Threading.Tasks.ValueTask<";

    private static readonly DiagnosticDescriptor UnsupportedUnion = new(
        id: "TSE003",
        title: "Partial union cannot receive generated forwarding",
        messageFormat: "Partial union '{0}' must be a top-level, public or internal union with at least one case, and a generic union needs distinct named case types, to receive generated forwarding",
        category: "TerraScale.Endpoints",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var referencesLibrary = context.CompilationProvider
            .Select(static (compilation, _) => compilation.GetTypeByMetadataName(UnionFromType) is not null);

        var unions = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is TypeDeclarationSyntax union
                    && union.Keyword.ValueText == "union"
                    && union.Modifiers.Any(SyntaxKind.PartialKeyword)
                    && union.Modifiers.Any(SyntaxKind.ReadOnlyKeyword),
                static (syntax, cancellationToken) => Inspect(syntax, cancellationToken))
            .Where(static union => union is not null)
            .Select(static (union, _) => union!);

        context.RegisterSourceOutput(unions.Combine(referencesLibrary), static (output, input) =>
        {
            var (union, enabled) = input;
            if (!enabled)
            {
                return;
            }

            if (union.Problem is { } problem)
            {
                output.ReportDiagnostic(Diagnostic.Create(UnsupportedUnion, problem.ToLocation(), union.DisplayName));
                return;
            }

            output.AddSource(union.HintName, SourceText.From(Emit(union), Encoding.UTF8));
        });
    }

    private static UnionModel? Inspect(GeneratorSyntaxContext syntax, CancellationToken cancellationToken)
    {
        if (syntax.SemanticModel.GetDeclaredSymbol(syntax.Node, cancellationToken) is not INamedTypeSymbol type || !UnionSymbols.IsUnion(type))
        {
            return null;
        }

        if (type.DeclaringSyntaxReferences.Length > 1 && type.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) != syntax.Node)
        {
            return null;
        }

        var caseTypes = UnionSymbols.CaseTypes(type);
        var cases = UnionSymbols.Cases(type);
        var supported = type.ContainingType is null
            && type.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            && !cases.IsEmpty
            && (type.TypeParameters.Length == 0 || CannotUnify(caseTypes));
        var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var typeParameters = type.TypeParameters.Length == 0
            ? string.Empty
            : "<" + string.Join(", ", type.TypeParameters.Select(static parameter => parameter.Name)) + ">";
        return new UnionModel(
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null,
            type.Name,
            name,
            type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal",
            cases,
            type.ToDisplayString(),
            supported ? null : LocationInfo.From(syntax.Node.GetLocation()),
            typeParameters,
            type.MetadataName.Replace('`', '_'));
    }

    private static bool CannotUnify(ImmutableArray<ITypeSymbol> caseTypes)
    {
        var definitions = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var caseType in caseTypes)
        {
            if (caseType is not INamedTypeSymbol named || !definitions.Add(named.OriginalDefinition))
            {
                return false;
            }
        }

        return true;
    }

    private static string Emit(UnionModel union)
    {
        var source = new StringBuilder();
        var self = union.FullyQualifiedName;
        var cases = union.Cases;
        var generic = union.TypeParameters.Length > 0;
        source.Append("#nullable enable\n\n");
        if (union.Namespace is { } ns)
        {
            source.Append("namespace ").Append(ns).Append("\n{\n");
        }

        source.Append("readonly partial union ").Append(union.Name).Append(union.TypeParameters).Append(" :");
        for (var c = 0; c < cases.Length; c++)
        {
            source.Append(c == 0 ? "\n    " : ",\n    ").Append(UnionFrom).Append(self).Append(", ").Append(cases[c]).Append('>');
        }

        source.Append("\n{\n");
        foreach (var item in cases)
        {
            source.Append("    static ").Append(self).Append(' ').Append(UnionFrom).Append(self).Append(", ").Append(item)
                .Append(">.FromCase(").Append(item).Append(" value) => new(value);\n");
        }

        if (generic)
        {
            AppendMembers(source, cases, "this");
            source.Append("}\n");
        }
        else
        {
            source.Append("}\n\n[global::System.CodeDom.Compiler.GeneratedCode(\"TerraScale.Endpoints.Generators\", \"4.0.0\")]\n")
                .Append(union.Accessibility).Append(" static class ").Append(union.Name).Append("Forwarding\n{\n")
                .Append("    extension(").Append(self).Append(" source)\n    {\n");
            AppendMembers(source, cases, "source");
            source.Append("    }\n}\n");
        }

        if (union.Namespace is not null)
        {
            source.Append("}\n");
        }

        return source.ToString();
    }

    private static void AppendMembers(StringBuilder source, ImmutableArray<string> cases, string receiver)
    {
        source.Append("\n        public TDest Forward<TDest>()\n");
        AppendConstraints(source, cases, -1);
        source.Append("            => ").Append(receiver).Append(" switch\n            {\n");
        for (var c = 0; c < cases.Length; c++)
        {
            AppendPick(source, cases[c], false);
        }

        source.Append("            };\n");

        for (var mapped = 0; mapped < cases.Length && cases.Length > 1; mapped++)
        {
            source.Append("\n        public TDest Map<TDest>(global::System.Func<").Append(cases[mapped]).Append(", TDest> map)\n");
            AppendConstraints(source, cases, mapped);
            AppendMapBody(source, cases, mapped, false, receiver);

            source.Append("\n        public ").Append(ValueTaskOf).Append("TDest> MapAsync<TDest>(global::System.Func<")
                .Append(cases[mapped]).Append(", ").Append(ValueTaskOf).Append("TDest>> map)\n");
            AppendConstraints(source, cases, mapped);
            AppendMapBody(source, cases, mapped, true, receiver);
        }
    }

    private static void AppendConstraints(StringBuilder source, ImmutableArray<string> cases, int skipped)
    {
        var first = true;
        for (var c = 0; c < cases.Length; c++)
        {
            if (c == skipped)
            {
                continue;
            }

            source.Append(first ? "            where TDest : " : ",\n                ").Append(UnionFrom).Append("TDest, ").Append(cases[c]).Append('>');
            first = false;
        }

        source.Append('\n');
    }

    private static void AppendMapBody(StringBuilder source, ImmutableArray<string> cases, int mapped, bool async, string receiver)
    {
        source.Append("        {\n            global::System.ArgumentNullException.ThrowIfNull(map);\n            return ").Append(receiver).Append(" switch\n            {\n");
        for (var c = 0; c < cases.Length; c++)
        {
            if (c == mapped)
            {
                source.Append("                ").Append(cases[c]).Append(" value => map(value),\n");
            }
            else
            {
                AppendPick(source, cases[c], async);
            }
        }

        source.Append("            };\n        }\n");
    }

    private static void AppendPick(StringBuilder source, string item, bool async)
    {
        source.Append("                ").Append(item).Append(" value => ");
        if (async)
        {
            source.Append("new ").Append(ValueTaskOf).Append("TDest>(");
        }

        source.Append(Pick).Append(item).Append(">(value)");
        source.Append(async ? "),\n" : ",\n");
    }

    private sealed record UnionModel(
        string? Namespace,
        string Name,
        string FullyQualifiedName,
        string Accessibility,
        ImmutableArray<string> Cases,
        string DisplayName,
        LocationInfo? Problem,
        string TypeParameters,
        string MetadataName)
    {
        public string HintName => (Namespace is null ? string.Empty : Namespace + ".") + MetadataName + ".UnionForward.g.cs";

        public bool Equals(UnionModel? other) =>
            other is not null
            && string.Equals(Namespace, other.Namespace, StringComparison.Ordinal)
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && string.Equals(FullyQualifiedName, other.FullyQualifiedName, StringComparison.Ordinal)
            && string.Equals(Accessibility, other.Accessibility, StringComparison.Ordinal)
            && string.Equals(DisplayName, other.DisplayName, StringComparison.Ordinal)
            && Cases.SequenceEqual(other.Cases, StringComparer.Ordinal)
            && Equals(Problem, other.Problem)
            && string.Equals(TypeParameters, other.TypeParameters, StringComparison.Ordinal)
            && string.Equals(MetadataName, other.MetadataName, StringComparison.Ordinal);

        public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(FullyQualifiedName);
    }
}

internal static class UnionSymbols
{
    public static bool IsUnion(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(static iface =>
            iface.Name == "IUnion" && iface.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices")
        || type.GetAttributes().Any(static attr =>
            attr.AttributeClass is { Name: "UnionAttribute" } cls
            && cls.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices");

    public static ImmutableArray<string> Cases(INamedTypeSymbol union) =>
        CaseTypes(union).Select(static caseType => caseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).ToImmutableArray();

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
