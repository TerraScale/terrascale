using System.Globalization;

namespace TerraScale.Functions.Runner.Launcher;

internal static class ProcessClock
{
    private static readonly long PageBytes = Environment.SystemPageSize;

    private const long NanosecondsPerTick = 10_000_000;

    public static long ThreadCpuNanoseconds(int pid, int thread)
    {
        var precise = Read($"/proc/{pid}/task/{thread}/schedstat", static text =>
        {
            var end = text.IndexOf(' ', StringComparison.Ordinal);
            return long.TryParse(end < 0 ? text.TrimEnd() : text[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var nanoseconds) ? nanoseconds : -1;
        });
        return precise >= 0 ? precise : Read($"/proc/{pid}/task/{thread}/stat", static text => TicksFromStat(text));
    }

    public static char State(int pid)
    {
        var state = Read($"/proc/{pid}/stat", static text =>
        {
            var close = text.LastIndexOf(')');
            return close >= 0 && close + 2 < text.Length ? text[close + 2] : -1;
        });
        return state < 0 ? '?' : (char)state;
    }

    public static bool UidInUse(int uid)
    {
        var text = uid.ToString(CultureInfo.InvariantCulture);
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            string? line;
            try
            {
                line = File.ReadLines(Path.Combine(directory, "status")).FirstOrDefault(static entry => entry.StartsWith("Uid:", StringComparison.Ordinal));
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                return true;
            }

            if (line is not null && line[4..].Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries).Contains(text, StringComparer.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static long Threads(int pid) => Read($"/proc/{pid}/stat", static text =>
    {
        var close = text.LastIndexOf(')');
        string[] fields = close < 0 ? [] : text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 17 && long.TryParse(fields[17], NumberStyles.None, CultureInfo.InvariantCulture, out var threads) ? threads : -1;
    });

    public static long ProcessTickNanoseconds(int pid) => Read($"/proc/{pid}/stat", static text => TicksFromStat(text));

    public static long ProcessCpuNanoseconds(int pid)
    {
        string[] tasks;
        try
        {
            tasks = Directory.GetDirectories($"/proc/{pid}/task");
        }
        catch (IOException)
        {
            return -1;
        }
        catch (UnauthorizedAccessException)
        {
            return -1;
        }

        long total = 0;
        foreach (var task in tasks)
        {
            if (int.TryParse(Path.GetFileName(task), NumberStyles.None, CultureInfo.InvariantCulture, out var thread))
            {
                total += Math.Max(0, ThreadCpuNanoseconds(pid, thread));
            }
        }

        return total;
    }

    private static long TicksFromStat(string text)
    {
        var close = text.LastIndexOf(')');
        if (close < 0)
        {
            return -1;
        }

        var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 12
            && long.TryParse(fields[11], NumberStyles.None, CultureInfo.InvariantCulture, out var user)
            && long.TryParse(fields[12], NumberStyles.None, CultureInfo.InvariantCulture, out var system)
            ? (user + system) * NanosecondsPerTick
            : -1;
    }

    private static long Read(string path, Func<string, long> parse)
    {
        try
        {
            return parse(File.ReadAllText(path));
        }
        catch (IOException)
        {
            return -1;
        }
        catch (UnauthorizedAccessException)
        {
            return -1;
        }
    }

    public static long ResidentBytes(int pid)
    {
        try
        {
            var text = File.ReadAllText($"/proc/{pid}/statm");
            var parts = text.Split(' ', 3);
            return parts.Length > 1 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pages) ? pages * PageBytes : -1;
        }
        catch (IOException)
        {
            return -1;
        }
        catch (UnauthorizedAccessException)
        {
            return -1;
        }
    }
}
