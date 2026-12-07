using System.Text.RegularExpressions;

namespace TerraScale.Dashboard.Pages;

public static partial class FieldPaths
{
    public const string Rule = "Field paths are up to 8 dot-separated segments; each starts with a letter and uses letters, digits or _ (for example status or address.city).";

    public static bool IsValid(string? value) => value is { Length: > 0 } && PathRegex().IsMatch(value);

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{0,62}(\\.[a-zA-Z][a-zA-Z0-9_]{0,62}){0,7}$", RegexOptions.CultureInvariant)]
    private static partial Regex PathRegex();
}
