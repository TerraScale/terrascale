using System.Globalization;
using System.Runtime.InteropServices;

namespace TerraScale.Sandbox;

internal static partial class Priority
{
    private const int SchedIdle = 5;
    private const int LowestNice = 19;

    [LibraryImport("libc", EntryPoint = "sched_setscheduler", SetLastError = true)]
    private static partial int SetScheduler(int pid, int policy, in int priority);

    [LibraryImport("libc", EntryPoint = "sched_getscheduler", SetLastError = true)]
    private static partial int GetScheduler(int pid);

    public static bool Lowest()
    {
        var done = new HashSet<int>();
        for (var pass = 0; pass < 4; pass++)
        {
            var threads = Threads();
            var fresh = threads.Where(done.Add).ToList();
            foreach (var thread in fresh)
            {
                if (Native.SetPriority(Native.PrioProcess, (uint)thread, LowestNice) != 0 || SetScheduler(thread, SchedIdle, 0) != 0)
                {
                    return false;
                }
            }

            if (fresh.Count == 0)
            {
                return threads.All(thread => GetScheduler(thread) == SchedIdle);
            }
        }

        return false;
    }

    public static string? FirstToBeKilled()
    {
        try
        {
            if (File.ReadAllText("/proc/self/oom_score_adj").Trim() == "1000")
            {
                return null;
            }

            File.WriteAllText("/proc/self/oom_score_adj", "1000");
            var value = File.ReadAllText("/proc/self/oom_score_adj").Trim();
            return value == "1000" ? null : $"memory: oom_score_adj is {value} after writing 1000";
        }
        catch (IOException error)
        {
            return "memory: oom_score_adj could not be raised to 1000: " + error.Message;
        }
        catch (UnauthorizedAccessException error)
        {
            return "memory: oom_score_adj could not be raised to 1000: " + error.Message;
        }
    }

    private static List<int> Threads() =>
        [.. Directory.GetDirectories("/proc/self/task").Select(path => int.Parse(Path.GetFileName(path), CultureInfo.InvariantCulture))];
}
