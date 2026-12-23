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

    public static bool FirstToBeKilled()
    {
        try
        {
            File.WriteAllText("/proc/self/oom_score_adj", "1000");
            return File.ReadAllText("/proc/self/oom_score_adj").Trim() == "1000";
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<int> Threads() =>
        [.. Directory.GetDirectories("/proc/self/task").Select(path => int.Parse(Path.GetFileName(path), CultureInfo.InvariantCulture))];
}
