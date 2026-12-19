using Microsoft.CodeAnalysis;

namespace TerraScale.Sdk.Generators;

internal sealed partial class ModelInspector
{
    private readonly Compilation compilation;
    private readonly IAssemblySymbol? sdkAssembly;
    private readonly LocationInfo? rootLocation;
    private readonly CancellationToken cancellationToken;
    private readonly Dictionary<string, Status> states = new(StringComparer.Ordinal);
    private readonly List<DocumentModel> documents = [];
    private readonly List<DiagnosticInfo> diagnostics = [];

    private ModelInspector(Compilation compilation, LocationInfo? rootLocation, CancellationToken cancellationToken)
    {
        this.compilation = compilation;
        this.rootLocation = rootLocation;
        this.cancellationToken = cancellationToken;
        sdkAssembly = compilation.GetTypeByMetadataName(DocumentCodecGenerator.RegistryType)?.ContainingAssembly;
    }

    private enum Status
    {
        InProgress,
        Generated,
        Failed,
    }

    private const int IgnoreUnspecified = -1;

    private const int IgnoreNever = 0;

    private const int IgnoreAlways = 1;

    private const int IgnoreWhenWritingDefault = 2;

    private const int IgnoreWhenWriting = 4;

    private const int IgnoreWhenReading = 5;

    public static DiscoveryResult InspectRoot(Compilation compilation, INamedTypeSymbol type, Location? location, CancellationToken cancellationToken)
    {
        var inspector = new ModelInspector(compilation, LocationInfo.From(location), cancellationToken);
        inspector.Analyze(type, isRoot: true);
        return new DiscoveryResult(EquatableArray.From(inspector.documents), EquatableArray.From(inspector.diagnostics));
    }

    public static DiscoveryResult OpenGeneric(ITypeSymbol type, Location? location) =>
        new(
            EquatableArray<DocumentModel>.Empty,
            EquatableArray.From([new DiagnosticInfo(DocumentCodecGenerator.OpenGenericId, type.ToDisplayString(), string.Empty, LocationInfo.From(location))]));

    public static bool IsUserObjectType(Compilation compilation, ITypeSymbol type)
    {
        var sdk = compilation.GetTypeByMetadataName(DocumentCodecGenerator.RegistryType)?.ContainingAssembly;
        return IsUserObjectType(type, sdk);
    }

    private static bool IsUserObjectType(ITypeSymbol type, IAssemblySymbol? sdk)
    {
        if (type is not INamedTypeSymbol named
            || named.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface)
            || named.SpecialType != SpecialType.None
            || named.IsAnonymousType
            || named.IsTupleType
            || named.IsImplicitClass
            || named.IsScriptClass)
        {
            return false;
        }

        if (sdk is not null && SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, sdk))
        {
            return false;
        }

        var root = SymbolFacts.RootNamespace(named);
        return !string.Equals(root, "System", StringComparison.Ordinal) && !string.Equals(root, "Microsoft", StringComparison.Ordinal);
    }

    private bool Analyze(INamedTypeSymbol type, bool isRoot)
    {
        type = (INamedTypeSymbol)type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        var key = type.ToDisplayString(SymbolFacts.KeyFormat);
        if (states.TryGetValue(key, out var status))
        {
            return status != Status.Failed;
        }

        cancellationToken.ThrowIfCancellationRequested();
        states[key] = Status.InProgress;
        var display = type.ToDisplayString();
        var location = isRoot ? rootLocation : SourceLocation(type) ?? rootLocation;

        if (SymbolFacts.ContainsTypeParameter(type))
        {
            return Fail(key, DocumentCodecGenerator.OpenGenericId, display, string.Empty, location);
        }

        if (!IsAccessible(type))
        {
            return Fail(key, DocumentCodecGenerator.InaccessibleId, display, string.Empty, location);
        }

        if (ShapeProblem(type) is { } shapeProblem)
        {
            return Fail(key, DocumentCodecGenerator.UnsupportedId, display, shapeProblem, location);
        }

        if (!TrySelectConstructor(type, out var constructor, out var fallbackConstructor, out var constructorProblem))
        {
            return Fail(key, DocumentCodecGenerator.UnsupportedId, display, constructorProblem, location);
        }

        if (!TryCollectDrafts(type, constructor, out var drafts, out var memberProblem))
        {
            return Fail(key, DocumentCodecGenerator.UnsupportedId, display, memberProblem, location);
        }

        if (!TryBindParameters(constructor, drafts, out var bindings, out var bindingProblem))
        {
            if (fallbackConstructor is null)
            {
                return Fail(key, DocumentCodecGenerator.UnsupportedId, display, bindingProblem, location);
            }

            constructor = fallbackConstructor;
            if (!TryCollectDrafts(type, constructor, out drafts, out memberProblem))
            {
                return Fail(key, DocumentCodecGenerator.UnsupportedId, display, memberProblem, location);
            }

            if (!TryBindParameters(constructor, drafts, out bindings, out bindingProblem))
            {
                return Fail(key, DocumentCodecGenerator.UnsupportedId, display, bindingProblem, location);
            }
        }

        var members = drafts
            .Where(static draft => !draft.Ignored)
            .Select(static (draft, index) => (draft, index))
            .OrderBy(static item => item.draft.Order)
            .ThenBy(static item => item.index)
            .Select(static item => item.draft)
            .ToList();

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in members)
        {
            if (!names.Add(member.JsonName))
            {
                return Fail(key, DocumentCodecGenerator.DuplicateId, display, member.JsonName, location);
            }

            if (!SymbolFacts.IsWellFormed(member.JsonName))
            {
                return Fail(key, DocumentCodecGenerator.UnsupportedId, display, "member '" + member.Symbol.Name + "' has a JSON name that is not valid UTF-16", location);
            }
        }

        var dependencies = new SortedSet<string>(StringComparer.Ordinal);
        var models = new List<MemberModel>(members.Count);
        foreach (var member in members)
        {
            if (!TryClassify(member.Type, member.StringEnum, out var shape, out var typeProblem))
            {
                return Fail(key, DocumentCodecGenerator.UnsupportedId, display, "member '" + member.Symbol.Name + "' " + typeProblem, location);
            }

            CollectDependencies(shape, dependencies);
            models.Add(member.ToModel(shape, bindings.TryGetValue(member, out var parameterIndex) ? parameterIndex : -1, cancellationToken));
        }

        if (type.IsValueType
            && models.Any(static model => model.CanWrite)
            && !models.Any(static model => model.CanRead)
            && type.InstanceConstructors.Any(static item => !item.IsStatic && item.Parameters.Length > 0))
        {
            return Fail(
                key,
                DocumentCodecGenerator.UnsupportedId,
                display,
                "struct members cannot be populated from JSON; annotate a matching constructor with [JsonConstructor]",
                location);
        }

        var parameters = new List<ParameterModel>();
        if (constructor is not null)
        {
            var bound = Enumerable.Repeat(-1, constructor.Parameters.Length).ToArray();
            for (var i = 0; i < models.Count; i++)
            {
                if (models[i].ParameterIndex >= 0)
                {
                    bound[models[i].ParameterIndex] = i;
                }
            }

            foreach (var parameter in constructor.Parameters)
            {
                parameters.Add(new ParameterModel(bound[parameter.Ordinal], SymbolFacts.DefaultValue(parameter)));
            }
        }

        dependencies.Remove(key);
        var collection = SymbolFacts.StringArgument(SymbolFacts.FindAttribute(type, SymbolFacts.SdkNamespace, "TerraScaleCollectionAttribute"));
        documents.Add(new DocumentModel(
            key,
            key,
            display,
            SymbolFacts.SafeName(key),
            string.IsNullOrEmpty(collection) ? null : collection,
            type.IsValueType,
            EquatableArray.From(parameters),
            EquatableArray.From(models),
            EquatableArray.From(dependencies)));
        states[key] = Status.Generated;
        return true;
    }

    private bool Fail(string key, string id, string subject, string detail, LocationInfo? location)
    {
        states[key] = Status.Failed;
        var diagnostic = new DiagnosticInfo(id, subject, detail, location);
        if (!diagnostics.Contains(diagnostic))
        {
            diagnostics.Add(diagnostic);
        }

        return false;
    }

    private static LocationInfo? SourceLocation(ISymbol symbol)
    {
        foreach (var location in symbol.Locations)
        {
            if (location.IsInSource)
            {
                return LocationInfo.From(location);
            }
        }

        return null;
    }

    private bool IsAccessible(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return IsAccessible(array.ElementType);
            case INamedTypeSymbol named:
                for (var current = named; current is not null; current = current.ContainingType)
                {
                    if (current.IsFileLocal
                        || current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                    {
                        return false;
                    }
                }

                return named.TypeArguments.All(IsAccessible) && compilation.IsSymbolAccessibleWithin(named, compilation.Assembly);
            default:
                return false;
        }
    }

    private static string? ShapeProblem(INamedTypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Interface)
        {
            return "interfaces cannot be instantiated by a generated codec";
        }

        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            return "only classes, records and structs are supported";
        }

        if (type.IsAbstract || type.IsStatic)
        {
            return "abstract and static types cannot be instantiated by a generated codec";
        }

        if (type.IsRefLikeType)
        {
            return "ref struct types are not supported";
        }

        if (SymbolFacts.HasAttribute(type, SymbolFacts.JsonSerializationNamespace, "JsonPolymorphicAttribute")
            || SymbolFacts.HasAttribute(type, SymbolFacts.JsonSerializationNamespace, "JsonDerivedTypeAttribute"))
        {
            return "[JsonPolymorphic] and [JsonDerivedType] are not supported";
        }

        return SymbolFacts.FindAttributeDerivedFrom(type, SymbolFacts.JsonSerializationNamespace, "JsonConverterAttribute") is not null
            ? "[JsonConverter] on the type is not supported"
            : null;
    }

    private bool TryCollectDrafts(INamedTypeSymbol type, IMethodSymbol? constructor, out List<MemberDraft> drafts, out string problem)
    {
        drafts = [];
        problem = string.Empty;
        var setsRequired = constructor is not null
            && SymbolFacts.HasAttribute(constructor, "System.Diagnostics.CodeAnalysis", "SetsRequiredMembersAttribute");
        foreach (var symbol in CollectMembers(type))
        {
            if (!TryCreateDraft(symbol, setsRequired, out var draft, out problem))
            {
                return false;
            }

            if (draft is not null)
            {
                drafts.Add(draft);
            }
        }

        return true;
    }

    private bool TrySelectConstructor(
        INamedTypeSymbol type,
        out IMethodSymbol? constructor,
        out IMethodSymbol? fallbackConstructor,
        out string problem)
    {
        constructor = null;
        fallbackConstructor = null;
        problem = string.Empty;
        var candidates = type.InstanceConstructors.Where(static item => !item.IsStatic).ToList();
        var annotated = candidates.Where(static item => SymbolFacts.HasAttribute(item, SymbolFacts.JsonSerializationNamespace, "JsonConstructorAttribute")).ToList();
        if (annotated.Count > 1)
        {
            problem = "more than one constructor is annotated with [JsonConstructor]";
            return false;
        }

        if (annotated.Count == 1)
        {
            if (!compilation.IsSymbolAccessibleWithin(annotated[0], compilation.Assembly))
            {
                problem = "the [JsonConstructor] constructor is not accessible";
                return false;
            }

            constructor = annotated[0];
            return true;
        }

        var parameterless = candidates.FirstOrDefault(static item => item.Parameters.Length == 0 && item.DeclaredAccessibility == Accessibility.Public);
        if (type.IsValueType)
        {
            if (parameterless is { IsImplicitlyDeclared: false })
            {
                constructor = parameterless;
                return true;
            }

            var parameterized = candidates.Where(static item => item.Parameters.Length > 0 && item.DeclaredAccessibility == Accessibility.Public).ToList();
            if (parameterized.Count == 1)
            {
                constructor = parameterized[0];
                fallbackConstructor = parameterless;
                return true;
            }

            constructor = parameterless;
            return true;
        }

        if (parameterless is not null)
        {
            constructor = parameterless;
            return true;
        }

        var publicConstructors = candidates.Where(static item => item.DeclaredAccessibility == Accessibility.Public).ToList();
        if (publicConstructors.Count == 1)
        {
            constructor = publicConstructors[0];
            return true;
        }

        problem = "there is no public parameterless constructor and no single public constructor; annotate one with [JsonConstructor]";
        return false;
    }

    private static IEnumerable<ISymbol> CollectMembers(INamedTypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); current = current.BaseType)
        {
            var fields = new List<ISymbol>();
            foreach (var member in current.GetMembers())
            {
                if (member.IsStatic || !seen.Add(member.Name))
                {
                    continue;
                }

                switch (member)
                {
                    case IPropertySymbol { IsIndexer: false, ReturnsByRef: false, ReturnsByRefReadonly: false, Parameters.Length: 0 }:
                        yield return member;
                        break;
                    case IFieldSymbol { IsConst: false, IsImplicitlyDeclared: false }:
                        fields.Add(member);
                        break;
                }
            }

            foreach (var field in fields)
            {
                yield return field;
            }
        }
    }

    private bool TryCreateDraft(ISymbol symbol, bool setsRequired, out MemberDraft? draft, out string problem)
    {
        draft = null;
        problem = string.Empty;
        var include = SymbolFacts.HasAttribute(symbol, SymbolFacts.JsonSerializationNamespace, "JsonIncludeAttribute");
        var type = symbol is IPropertySymbol property ? property.Type : ((IFieldSymbol)symbol).Type;
        var requiredMember = !setsRequired && symbol is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true };
        bool canGet;
        bool canSet;
        var isInit = false;
        if (symbol is IPropertySymbol prop)
        {
            if (prop.DeclaredAccessibility != Accessibility.Public && !include)
            {
                return !requiredMember || RequiredUnavailable(symbol, out problem);
            }

            canGet = prop.GetMethod is { } getter && AccessorUsable(getter, include);
            canSet = prop.SetMethod is { } setter && AccessorUsable(setter, include);
            isInit = prop.SetMethod is { IsInitOnly: true };
        }
        else
        {
            var field = (IFieldSymbol)symbol;
            if (!include || field.IsFixedSizeBuffer)
            {
                return !requiredMember || RequiredUnavailable(symbol, out problem);
            }

            canGet = compilation.IsSymbolAccessibleWithin(field, compilation.Assembly);
            canSet = canGet && !field.IsReadOnly;
        }

        if (include && !canGet && !canSet)
        {
            problem = "member '" + symbol.Name + "' is annotated with [JsonInclude] but is not accessible to the generated codec";
            return false;
        }

        if (SymbolFacts.HasAttribute(symbol, SymbolFacts.JsonSerializationNamespace, "JsonExtensionDataAttribute"))
        {
            problem = "member '" + symbol.Name + "' uses [JsonExtensionData], which is not supported";
            return false;
        }

        var stringEnum = false;
        if (SymbolFacts.FindAttributeDerivedFrom(symbol, SymbolFacts.JsonSerializationNamespace, "JsonConverterAttribute") is { } converter)
        {
            if (!IsStringEnumConverter(converter) || !IsEnumOrNullableEnum(type))
            {
                problem = "member '" + symbol.Name + "' uses [JsonConverter], which is not supported";
                return false;
            }

            stringEnum = true;
        }

        var ignore = IgnoreCondition(symbol);
        var ignored = ignore == IgnoreAlways;
        var jsonName = SymbolFacts.StringArgument(SymbolFacts.FindAttribute(symbol, SymbolFacts.JsonSerializationNamespace, "JsonPropertyNameAttribute"))
            ?? SymbolFacts.CamelCase(symbol.Name);
        var orderAttribute = SymbolFacts.FindAttribute(symbol, SymbolFacts.JsonSerializationNamespace, "JsonPropertyOrderAttribute");
        var order = orderAttribute is { ConstructorArguments.Length: > 0 } && orderAttribute.ConstructorArguments[0].Value is int value ? value : 0;
        var jsonRequired = requiredMember || SymbolFacts.HasAttribute(symbol, SymbolFacts.JsonSerializationNamespace, "JsonRequiredAttribute");
        if ((requiredMember && (ignored || !canSet)) || (jsonRequired && ignore == IgnoreWhenReading))
        {
            return RequiredUnavailable(symbol, out problem);
        }

        draft = new MemberDraft(
            symbol,
            type,
            jsonName,
            order,
            ignored,
            canGet && ignore != IgnoreWhenWriting,
            ignore == IgnoreWhenReading,
            canSet,
            isInit,
            requiredMember,
            jsonRequired,
            stringEnum,
            WriteConditionFor(type, ignore));
        return true;
    }

    private static bool RequiredUnavailable(ISymbol symbol, out string problem)
    {
        problem = "required member '" + symbol.Name + "' cannot be populated from JSON";
        return false;
    }

    private bool AccessorUsable(IMethodSymbol accessor, bool include) =>
        accessor.DeclaredAccessibility == Accessibility.Public
        || (include && compilation.IsSymbolAccessibleWithin(accessor, compilation.Assembly));

    private static int IgnoreCondition(ISymbol symbol)
    {
        var attribute = SymbolFacts.FindAttribute(symbol, SymbolFacts.JsonSerializationNamespace, "JsonIgnoreAttribute");
        if (attribute is null)
        {
            return IgnoreUnspecified;
        }

        foreach (var argument in attribute.NamedArguments)
        {
            if (string.Equals(argument.Key, "Condition", StringComparison.Ordinal) && argument.Value.Value is int condition)
            {
                return condition;
            }
        }

        return IgnoreAlways;
    }

    private static WriteCondition WriteConditionFor(ITypeSymbol type, int ignore)
    {
        var nullable = SymbolFacts.IsNullable(type);
        return ignore switch
        {
            IgnoreNever => WriteCondition.Always,
            IgnoreWhenWritingDefault => nullable ? WriteCondition.WhenNotNull : WriteCondition.WhenNotDefault,
            _ => nullable ? WriteCondition.WhenNotNull : WriteCondition.Always,
        };
    }

    private static bool IsStringEnumConverter(AttributeData attribute) =>
        attribute.ConstructorArguments.Length == 1
        && attribute.ConstructorArguments[0].Value is INamedTypeSymbol converterType
        && (SymbolFacts.Is(converterType, SymbolFacts.JsonSerializationNamespace, "JsonStringEnumConverter")
            || SymbolFacts.IsDefinition(converterType, SymbolFacts.JsonSerializationNamespace, "JsonStringEnumConverter`1"));

    private static bool IsEnumOrNullableEnum(ITypeSymbol type) =>
        type.TypeKind == TypeKind.Enum
        || (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable && nullable.TypeArguments[0].TypeKind == TypeKind.Enum);

    private static bool TryBindParameters(IMethodSymbol? constructor, List<MemberDraft> drafts, out Dictionary<MemberDraft, int> bindings, out string problem)
    {
        bindings = [];
        problem = string.Empty;
        if (constructor is null)
        {
            return true;
        }

        foreach (var parameter in constructor.Parameters)
        {
            if (parameter.RefKind is RefKind.Ref or RefKind.Out)
            {
                problem = "constructor parameter '" + parameter.Name + "' is passed by reference";
                return false;
            }

            var match = drafts.FirstOrDefault(draft => string.Equals(draft.Symbol.Name, parameter.Name, StringComparison.Ordinal))
                ?? drafts.FirstOrDefault(draft => string.Equals(draft.Symbol.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                problem = "constructor parameter '" + parameter.Name + "' does not match any public property or field";
                return false;
            }

            if (!SymbolEqualityComparer.Default.Equals(match.Type, parameter.Type))
            {
                problem = "constructor parameter '" + parameter.Name + "' does not have the same type as member '" + match.Symbol.Name + "'";
                return false;
            }

            if (bindings.ContainsKey(match))
            {
                problem = "more than one constructor parameter matches member '" + match.Symbol.Name + "'";
                return false;
            }

            bindings[match] = parameter.Ordinal;
        }

        return true;
    }

    private static void CollectDependencies(TypeShape shape, SortedSet<string> dependencies)
    {
        for (var current = shape; current is not null; current = current.Element)
        {
            if (current.ObjectKey is { } key)
            {
                dependencies.Add(key);
            }
        }
    }

    private sealed class MemberDraft(
        ISymbol symbol,
        ITypeSymbol type,
        string jsonName,
        int order,
        bool ignored,
        bool canWrite,
        bool ignoreWhenReading,
        bool canSet,
        bool isInit,
        bool isRequiredMember,
        bool isJsonRequired,
        bool stringEnum,
        WriteCondition condition)
    {
        public ISymbol Symbol { get; } = symbol;

        public ITypeSymbol Type { get; } = type;

        public string JsonName { get; } = jsonName;

        public int Order { get; } = order;

        public bool Ignored { get; } = ignored;

        public bool StringEnum { get; } = stringEnum;

        public MemberModel ToModel(TypeShape shape, int parameterIndex, CancellationToken cancellationToken)
        {
            var canRead = !ignoreWhenReading && (parameterIndex >= 0 || canSet);
            var assignment = MemberAssignment.None;
            var useTemplate = false;
            if (parameterIndex >= 0)
            {
                assignment = isRequiredMember ? MemberAssignment.Initializer : MemberAssignment.None;
            }
            else if (canRead)
            {
                if (isRequiredMember)
                {
                    assignment = MemberAssignment.Initializer;
                }
                else if (isInit)
                {
                    assignment = MemberAssignment.Initializer;
                    useTemplate = MayHaveInitializer(Symbol, cancellationToken);
                }
                else
                {
                    assignment = MemberAssignment.AfterConstruction;
                }
            }

            return new MemberModel(
                SymbolFacts.Identifier(Symbol.Name),
                JsonName,
                shape,
                canWrite,
                canRead,
                canRead ? parameterIndex : -1,
                assignment,
                isRequiredMember,
                isJsonRequired && canRead,
                useTemplate,
                condition);
        }
    }
}
