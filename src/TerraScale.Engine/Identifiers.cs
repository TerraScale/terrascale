using System.Text.RegularExpressions;

namespace TerraScale.Engine;

public static partial class Identifiers
{
    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{0,62}(\\.[a-zA-Z][a-zA-Z0-9_]{0,62}){0,7}$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPathRegex();

    [GeneratedRegex("^[a-zA-Z0-9_-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentIdRegex();

    public static bool IsValidName(string? value) =>
        value is { Length: > 0 } && NameRegex().IsMatch(value);

    public static bool IsValidFieldPath(string? value) =>
        value is { Length: > 0 } && FieldPathRegex().IsMatch(value);

    public static bool IsValidDocumentId(string? value) =>
        value is { Length: > 0 } && DocumentIdRegex().IsMatch(value);

    public const int MaxDatabaseKeyLength = 200;

    public static bool IsValidDatabaseKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxDatabaseKeyLength || value.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return false;
            }
        }

        return value[0] != '.';
    }

    public static string CollectionTable(string collectionName) =>
        $"col_{collectionName}";

    public static string FieldColumn(string fieldName) =>
        $"f_{fieldName}";

    public static string IndexName(string collectionName, string indexName) =>
        $"idx_{collectionName}_{indexName}";

    public static string UniqueFieldIndexName(string collectionName, string fieldName) =>
        $"uq_{collectionName}_f_{fieldName}";

    public static string FtsTable(string collectionName) =>
        $"fts_{collectionName}";

    public static string Quote(string identifier) =>
        $"\"{identifier}\"";
}
