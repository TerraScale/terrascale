using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Protocol;

public static class WireMapping
{
    public static BudgetWire ToWire(this FunctionBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return new BudgetWire(
            (long)budget.WallClock.TotalMilliseconds,
            (long)budget.Cpu.TotalMilliseconds,
            budget.MemoryBytes,
            budget.MaxStackBytes,
            budget.MaxResponseBytes,
            budget.MaxHostCalls,
            budget.MaxConcurrentHostCalls,
            budget.MaxLogLines,
            budget.MaxLogLineBytes,
            (long)budget.PrepareTime.TotalMilliseconds);
    }

    public static FunctionBudget FromWire(this BudgetWire budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        return new FunctionBudget(
            TimeSpan.FromMilliseconds(budget.WallClockMilliseconds),
            TimeSpan.FromMilliseconds(budget.CpuMilliseconds),
            budget.MemoryBytes,
            budget.MaxStackBytes,
            budget.MaxResponseBytes,
            budget.MaxHostCalls,
            budget.MaxConcurrentHostCalls,
            budget.MaxLogLines,
            budget.MaxLogLineBytes,
            TimeSpan.FromMilliseconds(budget.PrepareTimeMilliseconds));
    }

    public static InvocationWire ToWire(this FunctionInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return new InvocationWire(
            invocation.InvocationId,
            invocation.ProjectId,
            invocation.FunctionName,
            invocation.VersionId,
            invocation.Export,
            invocation.Attempt,
            invocation.CallDepth,
            invocation.StartedAt,
            EventCodec.Encode(invocation.Event),
            invocation.Settings);
    }

    public static EventDecode FromWire(this InvocationWire invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return EventCodec.Decode(invocation.Event) switch
        {
            FunctionEvent value => new FunctionInvocation(
                invocation.InvocationId,
                invocation.ProjectId,
                invocation.FunctionName,
                invocation.VersionId,
                invocation.Export,
                invocation.Attempt,
                invocation.CallDepth,
                invocation.StartedAt,
                value,
                invocation.Settings),
            FrameViolation violation => violation,
        };
    }

    public static LocationWire? ToWire(this FunctionSourceLocation? location) =>
        location is null ? null : new LocationWire(location.File, location.Line, location.Column);

    public static FunctionSourceLocation? FromWire(this LocationWire? location) =>
        location is null ? null : new FunctionSourceLocation(location.File, location.Line, location.Column);

    public static LogMessage ToWire(this FunctionLogLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return new LogMessage(line.At.ToUnixTimeMilliseconds(), line.Level, line.Message, line.Location.ToWire());
    }

    public static FunctionLogLine FromWire(this LogMessage line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return new FunctionLogLine(DateTimeOffset.FromUnixTimeMilliseconds(line.AtMilliseconds), line.Level, line.Message, line.Location.FromWire());
    }

    public static DiagnosticWire ToWire(this FunctionDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return new DiagnosticWire(diagnostic.Severity, diagnostic.Code, diagnostic.Message, diagnostic.Location.ToWire());
    }

    public static FunctionDiagnostic FromWire(this DiagnosticWire diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return new FunctionDiagnostic(diagnostic.Severity, diagnostic.Code, diagnostic.Message, diagnostic.Location.FromWire());
    }
}

public readonly union EventDecode(FunctionInvocation, FrameViolation);
