using System.Globalization;

namespace TerraScale.Server.Features.Health;

public readonly record struct ResidentMemory(long? AnonymousBytes, long? MappedFileBytes);

public static class ProcessMemory
{
    private const string StatusPath = "/proc/self/status";

    public static ResidentMemory Read()
    {
        if (!File.Exists(StatusPath))
        {
            return new ResidentMemory(null, null);
        }

        try
        {
            long? anonymous = null;
            long? file = null;
            long? shared = null;
            foreach (var line in File.ReadLines(StatusPath))
            {
                anonymous ??= Field(line, "RssAnon:");
                file ??= Field(line, "RssFile:");
                shared ??= Field(line, "RssShmem:");
            }

            return new ResidentMemory(anonymous, file is null && shared is null ? null : (file ?? 0) + (shared ?? 0));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ResidentMemory(null, null);
        }
    }

    private static long? Field(string line, string name)
    {
        if (!line.StartsWith(name, StringComparison.Ordinal))
        {
            return null;
        }

        var value = line.AsSpan(name.Length).Trim();
        var space = value.IndexOf(' ');
        var digits = space < 0 ? value : value[..space];
        return long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kilobytes) ? kilobytes * 1024 : null;
    }
}
