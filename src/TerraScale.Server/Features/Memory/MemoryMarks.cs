using System.Globalization;

namespace TerraScale.Server.Features.Memory;

public sealed record MemoryMarks(long LimitBytes, long CloseBytes, long RefuseBytes, long HoldBytes)
{
    public const string LimitVariable = "TS_MEMORY_LIMIT_MB";

    private const string GroupRoot = "/sys/fs/cgroup";
    private const string OwnGroupPath = "/proc/self/cgroup";
    private const string OwnGroupPrefix = "0::";
    private const int ClosePercent = 55;
    private const int RefusePercent = 75;
    private const int HoldPercent = 85;
    private const long BytesPerMegabyte = 1024 * 1024;

    public static MemoryMarks FromEnvironment() =>
        Of(int.TryParse(Environment.GetEnvironmentVariable(LimitVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var megabytes) && megabytes > 0
            ? megabytes * BytesPerMegabyte
            : ContainerLimit() ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    public static MemoryMarks Of(long limitBytes) =>
        new(limitBytes, limitBytes / 100 * ClosePercent, limitBytes / 100 * RefusePercent, limitBytes / 100 * HoldPercent);

    private static long? ContainerLimit()
    {
        try
        {
            var own = File.Exists(OwnGroupPath)
                ? File.ReadLines(OwnGroupPath).FirstOrDefault(static line => line.StartsWith(OwnGroupPrefix, StringComparison.Ordinal))
                : null;
            return Limit(Path.Combine(GroupRoot, own?[OwnGroupPrefix.Length..].Trim('/') ?? string.Empty)) ?? Limit(GroupRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long? Limit(string group)
    {
        var path = Path.Combine(group, "memory.max");
        return File.Exists(path)
            && long.TryParse(File.ReadAllText(path).AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
            && bytes > 0
                ? bytes
                : null;
    }
}
