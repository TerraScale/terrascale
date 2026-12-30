using System.Globalization;
using System.Diagnostics;

namespace TerraScale.Hosting;

internal readonly record struct ContainerLimits(
    long TotalMemoryBytes,
    int EffectiveCores,
    int? PidsLimit);

internal static class RuntimeLimits
{
    private const long MinMemoryBytes = 256L * 1024 * 1024;
    private const long MaxReasonableMemoryBytes = 1024L * 1024 * 1024 * 1024;
    private static readonly long MemorySampleIntervalTicks = Stopwatch.Frequency / 20;

    private static readonly Lock Gate = new();
    private static ContainerLimits? Cached;
    private static string? CachedCgroupMemoryCurrentPath;
    private static string? CachedCgroupMemoryStatPath;
    private static bool CgroupMemoryPathsResolved;
    private static long CachedMemoryBytes;
    private static long CachedMemoryTimestamp;

    public static ContainerLimits Current
    {
        get
        {
            if (Cached is { } limits)
            {
                return limits;
            }

            lock (Gate)
            {
                Cached ??= Probe();
                return Cached.Value;
            }
        }
    }

    public static ContainerLimits Refresh()
    {
        var probed = Probe();
        lock (Gate)
        {
            Cached = probed;
            CgroupMemoryPathsResolved = false;
            CachedCgroupMemoryCurrentPath = null;
            CachedCgroupMemoryStatPath = null;
            Volatile.Write(ref CachedMemoryTimestamp, 0);
        }

        return probed;
    }

    public static long ReadCurrentMemoryBytes() => ReadCurrentMemoryBytes(force: false);

    public static long ReadCurrentMemoryBytes(bool force)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force)
        {
            var last = Volatile.Read(ref CachedMemoryTimestamp);
            if (last != 0 && now - last < MemorySampleIntervalTicks)
            {
                return Volatile.Read(ref CachedMemoryBytes);
            }
        }

        var measured = MeasureCurrentMemoryBytes();
        Volatile.Write(ref CachedMemoryBytes, measured);
        Volatile.Write(ref CachedMemoryTimestamp, now);
        return measured;
    }

    public static int? ReadOptionalEnvInt(string name, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return null;
        }

        return Math.Clamp(parsed, min, max);
    }

    public static long? ReadOptionalEnvLong(string name, long min, long max)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return null;
        }

        return Math.Clamp(parsed, min, max);
    }

    private static long MeasureCurrentMemoryBytes()
    {
        if (OperatingSystem.IsLinux())
        {
            ResolveCgroupMemoryPaths(out var currentPath, out var statPath);
            if (currentPath is not null && TryReadPositiveLongFile(currentPath, out var current))
            {
                if (statPath is not null && TryReadReclaimableBytes(statPath, out var reclaimable))
                {
                    var workingSetBytes = current - reclaimable;
                    if (workingSetBytes > 0)
                    {
                        return workingSetBytes;
                    }
                }

                return current;
            }
        }

        var workingSet = Environment.WorkingSet;
        return workingSet > 0 ? workingSet : GC.GetTotalMemory(forceFullCollection: false);
    }

    private static bool TryReadReclaimableBytes(string statPath, out long reclaimable)
    {
        reclaimable = 0;
        try
        {
            long inactiveFile = 0;
            long slabReclaimable = 0;
            var found = false;
            foreach (var line in File.ReadLines(statPath))
            {
                if (line.StartsWith("inactive_file ", StringComparison.Ordinal))
                {
                    if (long.TryParse(line.AsSpan(14).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                    {
                        inactiveFile = parsed;
                        found = true;
                    }
                }
                else if (line.StartsWith("slab_reclaimable ", StringComparison.Ordinal))
                {
                    if (long.TryParse(line.AsSpan(17).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                    {
                        slabReclaimable = parsed;
                        found = true;
                    }
                }
                else if (line.StartsWith("total_inactive_file ", StringComparison.Ordinal))
                {
                    if (long.TryParse(line.AsSpan(20).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                    {
                        inactiveFile = parsed;
                        found = true;
                    }
                }
            }

            if (found)
            {
                reclaimable = inactiveFile + slabReclaimable;
                return true;
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    private static ContainerLimits Probe()
    {
        var gcAvailable = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long memory = gcAvailable > 0 ? gcAvailable : 2L * 1024 * 1024 * 1024;
        var cores = Math.Max(1, Environment.ProcessorCount);
        int? pidsLimit = null;

        if (OperatingSystem.IsLinux())
        {
            var cgroupV2Dir = FindCgroupV2Directory();
            if (cgroupV2Dir is not null)
            {
                if (TryReadCgroupV2MemoryMax(cgroupV2Dir, out var cgMem))
                {
                    memory = cgMem;
                }

                if (TryReadCgroupV2CpuCores(cgroupV2Dir, out var cgCores) && cgCores < cores)
                {
                    cores = cgCores;
                }

                if (TryReadCgroupV2PidsMax(cgroupV2Dir, out var cgPids))
                {
                    pidsLimit = cgPids;
                }
            }
            else
            {
                if (TryReadCgroupV1MemoryMax(out var cgMem))
                {
                    memory = cgMem;
                }

                if (TryReadCgroupV1CpuCores(out var cgCores) && cgCores < cores)
                {
                    cores = cgCores;
                }
            }
        }

        memory = Math.Clamp(memory, MinMemoryBytes, MaxReasonableMemoryBytes);
        cores = Math.Max(1, cores);
        return new ContainerLimits(memory, cores, pidsLimit);
    }

    private static void ResolveCgroupMemoryPaths(out string? currentPath, out string? statPath)
    {
        if (Volatile.Read(ref CgroupMemoryPathsResolved))
        {
            currentPath = CachedCgroupMemoryCurrentPath;
            statPath = CachedCgroupMemoryStatPath;
            return;
        }

        lock (Gate)
        {
            if (CgroupMemoryPathsResolved)
            {
                currentPath = CachedCgroupMemoryCurrentPath;
                statPath = CachedCgroupMemoryStatPath;
                return;
            }

            string? resolvedCurrent = null;
            string? resolvedStat = null;
            var dir = FindCgroupV2Directory();
            if (dir is not null)
            {
                var candidateCurrent = Path.Combine(dir, "memory.current");
                if (File.Exists(candidateCurrent))
                {
                    resolvedCurrent = candidateCurrent;
                    var candidateStat = Path.Combine(dir, "memory.stat");
                    if (File.Exists(candidateStat))
                    {
                        resolvedStat = candidateStat;
                    }
                }
            }
            else
            {
                const string v1Current = "/sys/fs/cgroup/memory/memory.usage_in_bytes";
                const string v1Stat = "/sys/fs/cgroup/memory/memory.stat";
                if (File.Exists(v1Current))
                {
                    resolvedCurrent = v1Current;
                    if (File.Exists(v1Stat))
                    {
                        resolvedStat = v1Stat;
                    }
                }
            }

            CachedCgroupMemoryCurrentPath = resolvedCurrent;
            CachedCgroupMemoryStatPath = resolvedStat;
            Volatile.Write(ref CgroupMemoryPathsResolved, true);
            currentPath = resolvedCurrent;
            statPath = resolvedStat;
        }
    }

    private static string? FindCgroupV2Directory()
    {
        try
        {
            if (!File.Exists("/proc/self/cgroup"))
            {
                return null;
            }

            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                if (!line.StartsWith("0::", StringComparison.Ordinal))
                {
                    continue;
                }

                var rel = line[3..].Trim();
                var full = rel.Length <= 1
                    ? "/sys/fs/cgroup"
                    : "/sys/fs/cgroup" + rel;
                if (Directory.Exists(full))
                {
                    return full;
                }

                if (Directory.Exists("/sys/fs/cgroup"))
                {
                    return "/sys/fs/cgroup";
                }
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static bool TryReadCgroupV2MemoryMax(string startDir, out long limit)
    {
        limit = long.MaxValue;
        var found = false;
        var dir = startDir;
        while (!string.IsNullOrEmpty(dir) && dir.StartsWith("/sys/fs/cgroup", StringComparison.Ordinal))
        {
            var path = Path.Combine(dir, "memory.max");
            if (TryReadPositiveLongFile(path, out var value) && value < MaxReasonableMemoryBytes)
            {
                if (value < limit)
                {
                    limit = value;
                }

                found = true;
            }

            if (string.Equals(dir, "/sys/fs/cgroup", StringComparison.Ordinal))
            {
                break;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return found;
    }

    private static bool TryReadCgroupV2CpuCores(string startDir, out int cores)
    {
        cores = int.MaxValue;
        var found = false;
        var dir = startDir;
        while (!string.IsNullOrEmpty(dir) && dir.StartsWith("/sys/fs/cgroup", StringComparison.Ordinal))
        {
            var path = Path.Combine(dir, "cpu.max");
            if (TryReadCpuMaxFile(path, out var parsed) && parsed < cores)
            {
                cores = parsed;
                found = true;
            }

            if (string.Equals(dir, "/sys/fs/cgroup", StringComparison.Ordinal))
            {
                break;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return found;
    }

    private static bool TryReadCgroupV2PidsMax(string startDir, out int pids)
    {
        pids = int.MaxValue;
        var found = false;
        var dir = startDir;
        while (!string.IsNullOrEmpty(dir) && dir.StartsWith("/sys/fs/cgroup", StringComparison.Ordinal))
        {
            var path = Path.Combine(dir, "pids.max");
            if (TryReadPositiveLongFile(path, out var value) && value > 0 && value < int.MaxValue)
            {
                var clamped = (int)value;
                if (clamped < pids)
                {
                    pids = clamped;
                }

                found = true;
            }

            if (string.Equals(dir, "/sys/fs/cgroup", StringComparison.Ordinal))
            {
                break;
            }

            dir = Path.GetDirectoryName(dir);
        }

        return found;
    }

    private static bool TryReadCpuMaxFile(string path, out int cores)
    {
        cores = 0;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var text = File.ReadAllText(path).Trim();
            var space = text.IndexOf(' ');
            if (space <= 0)
            {
                return false;
            }

            var quotaText = text.AsSpan(0, space).Trim();
            var periodText = text.AsSpan(space + 1).Trim();
            if (quotaText.Equals("max", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (long.TryParse(quotaText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var quota)
                && long.TryParse(periodText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var period)
                && quota > 0
                && period > 0)
            {
                cores = Math.Max(1, (int)Math.Ceiling((double)quota / period));
                return true;
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    private static bool TryReadCgroupV1MemoryMax(out long limit)
    {
        limit = 0;
        if (TryReadPositiveLongFile("/sys/fs/cgroup/memory/memory.limit_in_bytes", out var value)
            && value < MaxReasonableMemoryBytes)
        {
            limit = value;
            return true;
        }

        return false;
    }

    private static bool TryReadCgroupV1CpuCores(out int cores)
    {
        cores = 0;
        if (TryReadPositiveLongFile("/sys/fs/cgroup/cpu/cpu.cfs_quota_us", out var quota)
            && TryReadPositiveLongFile("/sys/fs/cgroup/cpu/cpu.cfs_period_us", out var period)
            && quota > 0
            && period > 0)
        {
            cores = Math.Max(1, (int)Math.Ceiling((double)quota / period));
            return true;
        }

        return false;
    }

    private static bool TryReadPositiveLongFile(string path, out long value)
    {
        value = 0;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var text = File.ReadAllText(path).Trim();
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
