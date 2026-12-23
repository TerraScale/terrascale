namespace TerraScale.Functions.Protocol;

public static class BuildIdentity
{
    public const string FileName = "build-id";

    public const string Development = "development";

    public static string Current { get; } = Read(AppContext.BaseDirectory);

    public static string Read(string directory)
    {
        var folder = new DirectoryInfo(directory);
        foreach (var candidate in new[] { folder, folder.Parent })
        {
            if (candidate is null)
            {
                continue;
            }

            var path = Path.Combine(candidate.FullName, FileName);
            try
            {
                var text = File.ReadAllText(path).Trim();
                if (text.Length is >= 8 and <= 64 && text.All(char.IsAsciiHexDigitLower))
                {
                    return text;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return Development;
    }
}
