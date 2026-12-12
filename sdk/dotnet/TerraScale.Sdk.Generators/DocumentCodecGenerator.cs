using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace TerraScale.Sdk.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class DocumentCodecGenerator : IIncrementalGenerator
{
    internal const string RegistryType = "TerraScale.Sdk.TerraScaleCodecRegistry";
    internal const string OpenGenericId = "TSDK001";
    internal const string InaccessibleId = "TSDK002";
    internal const string UnsupportedId = "TSDK003";
    internal const string DuplicateId = "TSDK004";

    private const string DocumentAttribute = "TerraScale.Sdk.TerraScaleDocumentAttribute";
    private const string CollectionAttribute = "TerraScale.Sdk.TerraScaleCollectionAttribute";
    private const string Category = "TerraScale.Sdk";

    private static readonly DiagnosticDescriptor OpenGeneric = new(
        id: OpenGenericId,
        title: "Open generic document type cannot be discovered automatically",
        messageFormat: "Document type '{0}' is an open generic type, so its TerraScale codec cannot be generated automatically; annotate concrete document types with [TerraScaleDocument] or pass JsonTypeInfo<T>",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Inaccessible = new(
        id: InaccessibleId,
        title: "Document type is not accessible to generated codec",
        messageFormat: "Document type '{0}' is private, protected or file-local, so the generated TerraScale codec cannot access it; make it public or internal",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Unsupported = new(
        id: UnsupportedId,
        title: "Document type shape is not supported by generated codec",
        messageFormat: "Document type '{0}' is not supported by the generated TerraScale codec: {1}; supply a custom JsonTypeInfo<T> or TerraScaleClientOptions.TypeInfoResolver",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Duplicate = new(
        id: DuplicateId,
        title: "Duplicate JSON property name on document type",
        messageFormat: "Document type '{0}' maps more than one member to the JSON property name '{1}'",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly ImmutableDictionary<string, ImmutableHashSet<string>> CallTargets = new Dictionary<string, ImmutableHashSet<string>>(StringComparer.Ordinal)
    {
        ["DatabaseClient"] = ImmutableHashSet.Create(StringComparer.Ordinal, "Collection"),
        ["TerraScaleClient"] = ImmutableHashSet.Create(StringComparer.Ordinal, "Queue"),
        ["LiveClient"] = ImmutableHashSet.Create(StringComparer.Ordinal, "Query", "Document", "Search"),
        ["TransactionBuilder"] = ImmutableHashSet.Create(StringComparer.Ordinal, "Create", "Update", "Upsert"),
    }.ToImmutableDictionary(StringComparer.Ordinal);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var enabled = context.CompilationProvider.Select(static (compilation, _) => IsEnabled(compilation));

        var documents = CollectResults(context.SyntaxProvider.ForAttributeWithMetadataName(
            DocumentAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (syntax, cancellationToken) => FromAttribute(syntax, cancellationToken)));

        var collections = CollectResults(context.SyntaxProvider.ForAttributeWithMetadataName(
            CollectionAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (syntax, cancellationToken) => FromAttribute(syntax, cancellationToken)));

        var calls = CollectResults(context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => IsCandidateCall(node),
                static (syntax, cancellationToken) => FromCall(syntax, cancellationToken))
            .Where(static result => result is not null)
            .Select(static (result, _) => result!));

        var plan = documents
            .Combine(collections)
            .Combine(calls)
            .Combine(enabled)
            .Select(static (input, _) => input.Right
                ? BuildPlan(input.Left.Left.Left, input.Left.Left.Right, input.Left.Right)
                : GenerationPlan.Empty);

        context.RegisterSourceOutput(plan.Select(static (p, _) => p.Documents), static (output, documents) =>
        {
            if (documents.Count > 0)
            {
                output.AddSource("TerraScale.Sdk.Codecs.g.cs", SourceText.From(CodecEmitter.Emit(documents), Encoding.UTF8));
            }
        });

        context.RegisterSourceOutput(plan.Select(static (p, _) => p.Diagnostics).Combine(context.CompilationProvider), static (output, input) =>
        {
            var (diagnostics, compilation) = input;
            foreach (var diagnostic in diagnostics)
            {
                output.ReportDiagnostic(Diagnostic.Create(
                    DescriptorFor(diagnostic.Id),
                    diagnostic.Location?.ToLocation(compilation) ?? Location.None,
                    diagnostic.Subject,
                    diagnostic.Detail));
            }
        });
    }

    private static IncrementalValueProvider<EquatableArray<DiscoveryResult>> CollectResults(IncrementalValuesProvider<DiscoveryResult> results) =>
        results
            .Where(static result => result.Documents.Count > 0 || result.Diagnostics.Count > 0)
            .Collect()
            .Select(static (found, _) => EquatableArray.From(found));

    private static bool IsEnabled(Compilation compilation) =>
        compilation.GetTypeByMetadataName(RegistryType) is { } registry
        && !SymbolEqualityComparer.Default.Equals(registry.ContainingAssembly, compilation.Assembly);

    private static DiagnosticDescriptor DescriptorFor(string id) => id switch
    {
        OpenGenericId => OpenGeneric,
        InaccessibleId => Inaccessible,
        DuplicateId => Duplicate,
        _ => Unsupported,
    };

    private static DiscoveryResult FromAttribute(GeneratorAttributeSyntaxContext syntax, CancellationToken cancellationToken)
    {
        if (syntax.TargetSymbol is not INamedTypeSymbol type || syntax.TargetNode is not TypeDeclarationSyntax declaration)
        {
            return DiscoveryResult.Empty;
        }

        return ModelInspector.InspectRoot(syntax.SemanticModel.Compilation, type, declaration.Identifier.GetLocation(), cancellationToken);
    }

    private static bool IsCandidateCall(SyntaxNode node)
    {
        if (node is not InvocationExpressionSyntax invocation)
        {
            return false;
        }

        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            _ => null,
        };

        return name switch
        {
            GenericNameSyntax generic => generic.TypeArgumentList.Arguments.Count == 1 && generic.Identifier.ValueText
                is "Collection" or "Queue" or "Query" or "Document" or "Search" or "Create" or "Update" or "Upsert",
            IdentifierNameSyntax identifier => IsInferredTarget(identifier.Identifier.ValueText, invocation.ArgumentList.Arguments.Count),
            _ => false,
        };
    }

    private static bool IsInferredTarget(string name, int arguments) => name switch
    {
        "Create" => arguments >= 1,
        "Update" or "Upsert" => arguments >= 2,
        _ => false,
    };

    private static DiscoveryResult? FromCall(GeneratorSyntaxContext syntax, CancellationToken cancellationToken)
    {
        var invocation = (InvocationExpressionSyntax)syntax.Node;
        if (syntax.SemanticModel.GetSymbolInfo(invocation, cancellationToken).Symbol is not IMethodSymbol method
            || !method.IsGenericMethod
            || method.TypeArguments.Length != 1
            || !IsCallTarget(method)
            || method.Parameters.Any(static parameter => IsJsonTypeInfo(parameter.Type)))
        {
            return null;
        }

        var argument = method.TypeArguments[0];
        var location = invocation.Expression switch
        {
            MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } => generic.TypeArgumentList.Arguments[0].GetLocation(),
            MemberBindingExpressionSyntax { Name: GenericNameSyntax generic } => generic.TypeArgumentList.Arguments[0].GetLocation(),
            MemberAccessExpressionSyntax access => access.Name.GetLocation(),
            MemberBindingExpressionSyntax binding => binding.Name.GetLocation(),
            _ => invocation.GetLocation(),
        };

        if (SymbolFacts.ContainsTypeParameter(argument))
        {
            return ModelInspector.OpenGeneric(argument, location);
        }

        var compilation = syntax.SemanticModel.Compilation;
        return argument is INamedTypeSymbol named && ModelInspector.IsUserObjectType(compilation, named)
            ? ModelInspector.InspectRoot(compilation, named, location, cancellationToken)
            : null;
    }

    private static bool IsCallTarget(IMethodSymbol method) =>
        method.ContainingType is { ContainingType: null } containing
        && CallTargets.TryGetValue(containing.Name, out var names)
        && names.Contains(method.Name)
        && string.Equals(SymbolFacts.NamespaceOf(containing), SymbolFacts.SdkNamespace, StringComparison.Ordinal);

    private static bool IsJsonTypeInfo(ITypeSymbol type) =>
        type is INamedTypeSymbol named
        && SymbolFacts.IsDefinition(named, "System.Text.Json.Serialization.Metadata", "JsonTypeInfo`1");

    private static GenerationPlan BuildPlan(
        EquatableArray<DiscoveryResult> documents,
        EquatableArray<DiscoveryResult> collections,
        EquatableArray<DiscoveryResult> calls)
    {
        var models = new Dictionary<string, DocumentModel>(StringComparer.Ordinal);
        var diagnostics = new List<DiagnosticInfo>();
        var seen = new HashSet<DiagnosticInfo>();
        foreach (var result in documents.Concat(collections).Concat(calls))
        {
            foreach (var document in result.Documents)
            {
                if (!models.ContainsKey(document.Key))
                {
                    models[document.Key] = document;
                }
            }

            foreach (var diagnostic in result.Diagnostics)
            {
                if (seen.Add(diagnostic))
                {
                    diagnostics.Add(diagnostic);
                }
            }
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var document in models.Values.ToList())
            {
                foreach (var dependency in document.Dependencies)
                {
                    if (models.ContainsKey(dependency))
                    {
                        continue;
                    }

                    models.Remove(document.Key);
                    var diagnostic = new DiagnosticInfo(
                        UnsupportedId,
                        document.DisplayName,
                        "it references type '" + SymbolFacts.DisplayKey(dependency) + "', which has no generated codec",
                        null);
                    if (seen.Add(diagnostic))
                    {
                        diagnostics.Add(diagnostic);
                    }

                    changed = true;
                    break;
                }
            }
        }

        return new GenerationPlan(
            EquatableArray.From(models.Values.OrderBy(static model => model.Key, StringComparer.Ordinal)),
            EquatableArray.From(diagnostics
                .OrderBy(static item => item.Location?.FilePath ?? string.Empty, StringComparer.Ordinal)
                .ThenBy(static item => item.Location?.Span.Start ?? -1)
                .ThenBy(static item => item.Id, StringComparer.Ordinal)
                .ThenBy(static item => item.Subject, StringComparer.Ordinal)
                .ThenBy(static item => item.Detail, StringComparer.Ordinal)));
    }
}
