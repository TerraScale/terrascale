using System.Text;

namespace TerraScale.Ui.Components.Apps;

public sealed class AppIds
{
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    public string Claim(string id)
    {
        var candidate = id;
        for (var n = 1; !_used.Add(candidate); n++)
        {
            candidate = $"{id}-n{n}";
        }
        return candidate;
    }

    public string Form(AppNode node, IEnumerable<AppNode> keys)
    {
        var hash = 2166136261u;
        foreach (var key in keys)
        {
            hash = Mix(hash, key.Name);
            hash = Mix(hash, "=");
            hash = Mix(hash, key.Value);
            hash = Mix(hash, "&");
        }
        return Claim($"ts-f-{Slug(node.Action)}-{hash:x8}");
    }

    public string Field(string formId, string? name, string fallback) =>
        name is { Length: > 0 } ? Claim($"{formId}-{Slug(name)}") : Claim(fallback);

    public static IEnumerable<AppNode> Hidden(IReadOnlyList<AppNode>? nodes)
    {
        foreach (var node in nodes ?? [])
        {
            if (node.Kind == "hidden")
            {
                yield return node;
            }
            foreach (var child in Hidden(node.Children))
            {
                yield return child;
            }
        }
    }

    private static uint Mix(uint hash, string? text)
    {
        foreach (var b in Encoding.UTF8.GetBytes(text ?? string.Empty))
        {
            hash = (hash ^ b) * 16777619u;
        }
        return hash;
    }

    private static string Slug(string? text)
    {
        var builder = new StringBuilder(Math.Min(text?.Length ?? 0, 40));
        foreach (var c in text ?? string.Empty)
        {
            if (builder.Length == 40)
            {
                break;
            }
            builder.Append(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-');
        }
        return builder.Length == 0 ? "x" : builder.ToString();
    }
}
