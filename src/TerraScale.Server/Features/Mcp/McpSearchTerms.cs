using System.Collections.Frozen;

namespace TerraScale.Server.Features.Mcp;

internal static class McpSearchTerms
{
    private static readonly FrozenSet<string> Ignored = new[]
    {
        "a", "an", "the", "to", "of", "for", "in", "on", "my", "i", "how", "do", "does", "can", "with", "and", "or", "from", "by",
        "into", "is", "are", "what", "which", "all", "via", "using", "use", "want", "please", "some", "this", "that", "it", "be",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string[]> Synonyms = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["insert"] = ["create"], ["add"] = ["create", "add"], ["new"] = ["create"], ["make"] = ["create"],
        ["upload"] = ["put", "upload"], ["download"] = ["get", "download"], ["fetch"] = ["get"], ["read"] = ["get", "read"], ["show"] = ["get", "list"],
        ["remove"] = ["delete", "remove"], ["erase"] = ["delete"], ["destroy"] = ["delete"], ["drop"] = ["drop", "delete"],
        ["edit"] = ["update"], ["modify"] = ["update"], ["change"] = ["update", "change"], ["patch"] = ["update"], ["rename"] = ["update", "rename"],
        ["find"] = ["query", "search"], ["filter"] = ["query", "filter"], ["lookup"] = ["get", "query"],
        ["file"] = ["object", "file"], ["blob"] = ["object"], ["folder"] = ["bucket"], ["table"] = ["collection"], ["row"] = ["document"], ["record"] = ["document", "record"],
        ["pay"] = ["billing", "checkout"], ["payment"] = ["billing", "checkout"], ["subscribe"] = ["checkout", "subscription"], ["upgrade"] = ["checkout", "plan"],
        ["invoice"] = ["billing", "portal"], ["price"] = ["plan"], ["pricing"] = ["plan"], ["cost"] = ["usage", "billing"], ["budget"] = ["budget"],
        ["signin"] = ["login"], ["signout"] = ["logout"], ["account"] = ["me", "account"], ["profile"] = ["me"], ["user"] = ["me", "user"],
        ["team"] = ["member", "team"], ["semantic"] = ["vector"], ["embedding"] = ["vector"], ["similarity"] = ["vector"], ["similar"] = ["vector"],
        ["snapshot"] = ["backup"], ["restore"] = ["restore", "backup"], ["hook"] = ["webhook"], ["stream"] = ["live", "events"], ["subscription"] = ["subscription", "live"],
        ["schema"] = ["schema", "field", "collection"], ["key"] = ["key"], ["token"] = ["token", "key"],
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static string[][] Parse(string query) => [.. Words(query).Distinct(StringComparer.OrdinalIgnoreCase).Take(12).Select(Variants)];

    public static string Compact(string query) => string.Concat(Words(query));

    private static string[] Words(string query)
    {
        var words = query.Split([' ', '-', '_', '/', '.', ',', '?', '!', ':', ';', '(', ')', '"', '\''], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var meaningful = words.Where(w => !Ignored.Contains(w)).ToArray();
        return meaningful.Length > 0 ? meaningful : words;
    }

    private static string[] Variants(string word)
    {
        var variants = new List<string> { word };
        var singular = word.Length > 4 && word.EndsWith("ies", StringComparison.OrdinalIgnoreCase) ? word[..^3] + "y"
            : word.Length > 4 && word.EndsWith("ses", StringComparison.OrdinalIgnoreCase) ? word[..^2]
            : word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.OrdinalIgnoreCase) ? word[..^1]
            : null;
        if (singular is not null)
        {
            variants.Add(singular);
        }
        foreach (var key in (ReadOnlySpan<string?>)[word, singular])
        {
            if (key is not null && Synonyms.TryGetValue(key, out var mapped))
            {
                variants.AddRange(mapped);
            }
        }
        return [.. variants.Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
