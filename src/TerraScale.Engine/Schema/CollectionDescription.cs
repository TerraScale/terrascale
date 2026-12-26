namespace TerraScale.Engine.Schema;

public static class CollectionDescription
{
    public const int MaxLength = 500;

    public static string? Normalize(string? value) =>
        value?.Trim().ReplaceLineEndings("\n") is { Length: > 0 } text ? text : null;

    public static string? Validate(string? value)
    {
        if (value is { Length: > MaxLength })
        {
            return $"Collection descriptions can have up to {MaxLength} characters.";
        }

        return value?.Any(static c => char.IsControl(c) && c is not ('\n' or '\t')) == true
            ? "Remove control characters from the collection description."
            : null;
    }
}
