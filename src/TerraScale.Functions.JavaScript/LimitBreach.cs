namespace TerraScale.Functions.JavaScript;

internal sealed class LimitBreach(string kind, long limit, long observed)
    : Exception($"the function exceeded its {kind} limit ({observed} of {limit})")
{
    public string Kind { get; } = kind;
    public long Limit { get; } = limit;
    public long Observed { get; } = observed;
}

internal sealed class HostFault(string message) : Exception(message);
