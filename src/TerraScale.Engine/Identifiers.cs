using System.Buffers;
using System.Text.RegularExpressions;

namespace TerraScale.Engine;

public static partial class Identifiers
{
    private static readonly SearchValues<char> DocumentIdChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-");

    private static readonly SearchValues<char> NameTailChars =
        SearchValues.Create("abcdefghijklmnopqrstuvwxyz0123456789_");

    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{0,62}(\\.[a-zA-Z][a-zA-Z0-9_]{0,62}){0,7}$", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPathRegex();

    public static bool IsValidName(string? value) =>
        value is { Length: >= 1 and <= 63 }
        && (uint)(value[0] - 'a') <= ('z' - 'a')
        && (value.Length == 1 || value.AsSpan(1).IndexOfAnyExcept(NameTailChars) < 0);

    public static bool IsValidFieldPath(string? value) =>
        value is { Length: > 0 } && FieldPathRegex().IsMatch(value);

    public const string InvalidDocumentIdMessage = "Document id must match ^[a-zA-Z0-9_-]{1,128}$.";

    public static bool IsValidDocumentId(string? value) =>
        value is { Length: >= 1 and <= 128 }
        && value.AsSpan().IndexOfAnyExcept(DocumentIdChars) < 0;

    public const int MaxDatabaseKeyLength = 200;

    public static bool IsValidDatabaseKey(string? value)
    {
        if (value is not { Length: >= 1 and <= MaxDatabaseKeyLength } || value[0] == '.')
        {
            return false;
        }

        var hasNonWhitespace = false;
        var prevDot = false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (char.IsControl(ch))
            {
                return false;
            }
            if (ch == '.')
            {
                if (prevDot)
                {
                    return false;
                }
                prevDot = true;
                hasNonWhitespace = true;
            }
            else
            {
                prevDot = false;
                if (!char.IsWhiteSpace(ch))
                {
                    hasNonWhitespace = true;
                }
            }
        }

        return hasNonWhitespace;
    }

    public static string CollectionTable(string collectionName) =>
        $"col_{collectionName}";

    public static string FieldColumn(string fieldName) =>
        $"f_{fieldName}";

    public static string IndexName(string collectionName, string indexName) =>
        $"idx_{collectionName}.{indexName}";

    public static string UniqueFieldIndexName(string collectionName, string fieldName) =>
        $"uq_{collectionName}.{fieldName}";

    public static string FtsTable(string collectionName) =>
        $"fts_{collectionName}";

    public static string Quote(string identifier) =>
        $"\"{identifier}\"";
}
