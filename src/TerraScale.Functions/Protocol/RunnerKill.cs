namespace TerraScale.Functions.Protocol;

public enum RunnerKill
{
    Memory,
    WallClock,
    Cpu,
    Stack,
    IdleCpu,
    Deferred,
    Threads,
}

public static class RunnerKills
{
    public static string Name(RunnerKill kill) => kill switch
    {
        RunnerKill.Memory => "memory",
        RunnerKill.WallClock => "wall_clock",
        RunnerKill.Cpu => "cpu",
        RunnerKill.Stack => "stack",
        RunnerKill.IdleCpu => "idle_cpu",
        RunnerKill.Deferred => "deferred",
        RunnerKill.Threads => "threads",
        _ => throw new ArgumentOutOfRangeException(nameof(kill)),
    };

    public static RunnerKill? Parse(string name) => name switch
    {
        "memory" => RunnerKill.Memory,
        "wall_clock" => RunnerKill.WallClock,
        "cpu" => RunnerKill.Cpu,
        "stack" => RunnerKill.Stack,
        "idle_cpu" => RunnerKill.IdleCpu,
        "deferred" => RunnerKill.Deferred,
        "threads" => RunnerKill.Threads,
        _ => null,
    };
}
