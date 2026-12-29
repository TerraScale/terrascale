using System.ComponentModel;
using System.Text.Json.Serialization;

namespace TerraScale.Engine.Query;

[JsonConverter(typeof(StrictEnumConverter<SearchMatch>))]
public enum SearchMatch
{
    All,
    Any,
}

[JsonConverter(typeof(StrictEnumConverter<SearchLanguage>))]
public enum SearchLanguage
{
    Pt,
    En,
}

public sealed record SearchVector(string Field, IReadOnlyList<double> Vector);

public static class SearchLimits
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 200;
    public const int MaxIdsLimit = 1000;
    public const int HybridDepth = 1000;
    public const int RankOffset = 60;
}

public sealed record SearchRequest(
    string Query,
    int Limit = SearchLimits.DefaultLimit,
    int Offset = 0,
    FilterNode? Where = null,
    IReadOnlyList<IncludeSpec>? Include = null,
    IReadOnlyList<string>? Select = null,
    bool IncludeTotal = true,
    [property: Description("all (default) finds documents with every word. any finds documents with at least one word; those with more of the words come first.")] SearchMatch Match = SearchMatch.All,
    [property: Description("Also match other forms of each word, such as plurals, in these languages: pt, en.")] IReadOnlyList<SearchLanguage>? Languages = null,
    [property: Description("Add score to every item. Its whole part is the number of matched words, its fraction the relevance. Always present with match any, languages, idsOnly and vector.")] bool Scores = false,
    [property: Description("Return only id and score of each hit. limit may then be up to 1000. Cannot be combined with select or include.")] bool IdsOnly = false,
    [property: Description("Also rank by cosine similarity to this vector and join both rankings into one. where applies to both. total is then -1.")] SearchVector? Vector = null)
{
    [JsonIgnore]
    public bool IsScored => Scores || IdsOnly || Match == SearchMatch.Any || Languages is { Count: > 0 } || Vector is not null;
}
