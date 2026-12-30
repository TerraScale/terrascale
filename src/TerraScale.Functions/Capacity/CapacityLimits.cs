namespace TerraScale.Functions.Capacity;

public sealed record PlanConcurrency(int Free, int Hobby, int Pro, int Scale, int Enterprise)
{
    public static PlanConcurrency Default { get; } = new(1, 2, 4, 8, 8);

    public int For(FunctionPlan plan) => plan switch
    {
        FunctionPlan.Free => Free,
        FunctionPlan.Hobby => Hobby,
        FunctionPlan.Pro => Pro,
        FunctionPlan.Scale => Scale,
        FunctionPlan.Enterprise => Enterprise,
        _ => throw new ArgumentOutOfRangeException(nameof(plan)),
    };
}

public sealed record GuardMargin(double P95Ratio, double P99Ratio, double P95FloorMs, double P99FloorMs, double PressurePercent)
{
    public static GuardMargin Default { get; } = new(0.25, 0.50, 10.0, 25.0, 10.0);

    public double P95Limit(double baselineMs, int multiple) => baselineMs + (multiple * Math.Max(baselineMs * P95Ratio, P95FloorMs));

    public double P99Limit(double baselineMs, int multiple) => baselineMs + (multiple * Math.Max(baselineMs * P99Ratio, P99FloorMs));
}

public sealed record CapacityLimits(int Slots, long CpuMilli, long MemoryBytes, PlanConcurrency Plans, GuardMargin Margin)
{
    public const int MaxSlots = 256;
    public const int MaxPlanConcurrency = 64;
    public const long MinCpuMilli = 10;
    public const long MinMemoryBytes = 64L << 20;

    public static CapacityLimits Default { get; } = new(8, 300, 512L << 20, PlanConcurrency.Default, GuardMargin.Default);

    public CapacityLimitsCheck Check()
    {
        if (Slots is < 1 or > MaxSlots)
        {
            return new CapacityLimitsRefused("slots", $"slots must be between 1 and {MaxSlots}", MaxSlots);
        }

        if (CpuMilli < MinCpuMilli)
        {
            return new CapacityLimitsRefused("cpuMilli", $"cpuMilli must be at least {MinCpuMilli}", null);
        }

        if (MemoryBytes < MinMemoryBytes)
        {
            return new CapacityLimitsRefused("memoryBytes", $"memoryBytes must be at least {MinMemoryBytes}", null);
        }

        foreach (var (name, value) in new[] { ("free", Plans.Free), ("hobby", Plans.Hobby), ("pro", Plans.Pro), ("scale", Plans.Scale), ("enterprise", Plans.Enterprise) })
        {
            if (value is < 1 or > MaxPlanConcurrency)
            {
                return new CapacityLimitsRefused($"plans.{name}", $"the {name} plan concurrency must be between 1 and {MaxPlanConcurrency}", MaxPlanConcurrency);
            }
        }

        if (!InRange(Margin.P95Ratio, 0.01, 2) || !InRange(Margin.P99Ratio, 0.01, 2))
        {
            return new CapacityLimitsRefused("margin", "the p95 and p99 margin ratios must be between 0.01 and 2", null);
        }

        if (!InRange(Margin.P95FloorMs, 0.1, 1000) || !InRange(Margin.P99FloorMs, 0.1, 1000))
        {
            return new CapacityLimitsRefused("margin", "the p95 and p99 margin floors must be between 0.1 and 1000 ms", null);
        }

        return !InRange(Margin.PressurePercent, 1, 100)
            ? new CapacityLimitsRefused("margin.pressurePercent", "the memory pressure limit must be between 1 and 100 percent", null)
            : this;
    }

    private static bool InRange(double value, double low, double high) => double.IsFinite(value) && value >= low && value <= high;
}

public sealed record CapacityLimitsRefused(string Field, string Message, long? Bound);

public readonly union CapacityLimitsCheck(CapacityLimits, CapacityLimitsRefused);
