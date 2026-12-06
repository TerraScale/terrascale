using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace TerraScale.Sdk.Generators;

internal enum ShapeKind
{
    String,
    Boolean,
    Byte,
    SByte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Single,
    Double,
    Decimal,
    Char,
    DateTime,
    DateTimeOffset,
    DateOnly,
    TimeOnly,
    TimeSpan,
    Guid,
    Uri,
    Bytes,
    JsonElement,
    JsonNode,
    JsonObject,
    JsonArray,
    Enum,
    Nullable,
    Array,
    List,
    HashSet,
    ImmutableArray,
    Dictionary,
    Object,
}

internal enum MemberAssignment
{
    None,
    Initializer,
    AfterConstruction,
}

internal enum WriteCondition
{
    Always,
    WhenNotNull,
    WhenNotDefault,
}

internal sealed record EnumMemberModel(string Name, string JsonName, string Value);

internal sealed record EnumShape(bool IsUnsigned, bool AsString, bool IsFlags, EquatableArray<EnumMemberModel> Members);

internal sealed record TypeShape(ShapeKind Kind, string TypeName, bool IsValueType, TypeShape? Element, string? ObjectKey, EnumShape? Enum)
{
    public string Key => Kind + "|" + TypeName + "|" + (Enum is { AsString: true } ? "s" : string.Empty) + "|" + Element?.Key;
}

internal sealed record MemberModel(
    string Name,
    string JsonName,
    TypeShape Shape,
    bool CanWrite,
    bool CanRead,
    int ParameterIndex,
    MemberAssignment Assignment,
    bool IsRequiredMember,
    bool IsJsonRequired,
    bool UseTemplate,
    WriteCondition Condition)
{
    public bool NeedsFlag => CanRead && (Assignment == MemberAssignment.AfterConstruction || UseTemplate || IsJsonRequired);
}

internal sealed record ParameterModel(int MemberIndex, string DefaultValue);

internal sealed record DocumentModel(
    string Key,
    string TypeName,
    string DisplayName,
    string SafeName,
    string? CollectionName,
    bool IsValueType,
    EquatableArray<ParameterModel> Parameters,
    EquatableArray<MemberModel> Members,
    EquatableArray<string> Dependencies);

internal sealed record DiagnosticInfo(string Id, string Subject, string Detail, LocationInfo? Location);

internal sealed record DiscoveryResult(EquatableArray<DocumentModel> Documents, EquatableArray<DiagnosticInfo> Diagnostics)
{
    public static DiscoveryResult Empty { get; } = new(EquatableArray<DocumentModel>.Empty, EquatableArray<DiagnosticInfo>.Empty);
}

internal sealed record GenerationPlan(EquatableArray<DocumentModel> Documents, EquatableArray<DiagnosticInfo> Diagnostics)
{
    public static GenerationPlan Empty { get; } = new(EquatableArray<DocumentModel>.Empty, EquatableArray<DiagnosticInfo>.Empty);
}

internal sealed record LocationInfo(string FilePath, TextSpan Span, LinePositionSpan LineSpan)
{
    public static LocationInfo? From(Location? location)
    {
        if (location is null || !location.IsInSource)
        {
            return null;
        }

        var lineSpan = location.GetLineSpan();
        return new(lineSpan.Path, location.SourceSpan, lineSpan.Span);
    }

    public Location ToLocation(Compilation compilation)
    {
        foreach (var tree in compilation.SyntaxTrees)
        {
            if (string.Equals(tree.FilePath, FilePath, StringComparison.Ordinal))
            {
                return Location.Create(tree, Span);
            }
        }
        return Location.Create(FilePath, Span, LineSpan);
    }
}
