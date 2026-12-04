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
        messageFormat: "Partial union '{0}' must be a non-generic, top-level, public or internal union with at least one case to receive generated forwarding",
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

        var cases = UnionSymbols.Cases(type);
        var supported = type.ContainingType is null
            && type.TypeParameters.Length == 0
            && type.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
            && !cases.IsEmpty;
        var name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return new UnionModel(
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null,
            type.Name,
            name,
            type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal",
            cases,
            type.ToDisplayString(),
            supported ? null : LocationInfo.From(syntax.Node.GetLocation()));
    }

    private static string Emit(UnionModel union)
    {
        var source = new StringBuilder();
        var self = union.FullyQualifiedName;
        var cases = union.Cases;
        source.Append("#nullable enable\n\n");
        if (union.Namespace is { } ns)
        {
            source.Append("namespace ").Append(ns).Append("\n{\n");
        }

        source.Append("readonly partial union ").Append(union.Name).Append(" :");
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

        source.Append("}\n\n[global::System.CodeDom.Compiler.GeneratedCode(\"TerraScale.Endpoints.Generators\", \"3.0.0\")]\n")
            .Append(union.Accessibility).Append(" static class ").Append(union.Name).Append("Forwarding\n{\n")
            .Append("    extension(").Append(self).Append(" source)\n    {\n")
            .Append("        public TDest Forward<TDest>()\n");
        AppendConstraints(source, cases, -1);
        source.Append("            => source switch\n            {\n");
        for (var c = 0; c < cases.Length; c++)
        {
            AppendPick(source, cases[c], false);
        }

        source.Append("            };\n");

        for (var mapped = 0; mapped < cases.Length && cases.Length > 1; mapped++)
        {
            source.Append("\n        public TDest Map<TDest>(global::System.Func<").Append(cases[mapped]).Append(", TDest> map)\n");
            AppendConstraints(source, cases, mapped);
            AppendMapBody(source, cases, mapped, false);

            source.Append("\n        public ").Append(ValueTaskOf).Append("TDest> MapAsync<TDest>(global::System.Func<")
                .Append(cases[mapped]).Append(", ").Append(ValueTaskOf).Append("TDest>> map)\n");
            AppendConstraints(source, cases, mapped);
            AppendMapBody(source, cases, mapped, true);
        }

        source.Append("    }\n}\n");
        if (union.Namespace is not null)
        {
            source.Append("}\n");
        }

        return source.ToString();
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

    private static void AppendMapBody(StringBuilder source, ImmutableArray<string> cases, int mapped, bool async)
    {
        source.Append("        {\n            global::System.ArgumentNullException.ThrowIfNull(map);\n            return source switch\n            {\n");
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
        LocationInfo? Problem)
    {
        public string HintName => FullyQualifiedName.Replace("global::", string.Empty) + ".UnionForward.g.cs";

        public bool Equals(UnionModel? other) =>
            other is not null
            && string.Equals(Namespace, other.Namespace, StringComparison.Ordinal)
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && string.Equals(FullyQualifiedName, other.FullyQualifiedName, StringComparison.Ordinal)
            && string.Equals(Accessibility, other.Accessibility, StringComparison.Ordinal)
            && string.Equals(DisplayName, other.DisplayName, StringComparison.Ordinal)
            && Cases.SequenceEqual(other.Cases, StringComparer.Ordinal)
            && Equals(Problem, other.Problem);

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

    public static ImmutableArray<string> Cases(INamedTypeSymbol union)
    {
        var cases = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ctor in union.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility != Accessibility.Public
                || ctor.Parameters.Length != 1
                || SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, union))
            {
                continue;
            }

            var formatted = ctor.Parameters[0].Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (seen.Add(formatted))
            {
                cases.Add(formatted);
            }
        }

        return cases.ToImmutable();
    }
}
