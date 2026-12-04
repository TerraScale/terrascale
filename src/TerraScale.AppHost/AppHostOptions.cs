namespace TerraScale.AppHost;

internal sealed record AppHostOptions(bool Prove, bool WanLatency, IReadOnlyList<string> AspireArgs)
{
    public const string ProveFlag = "--prove";
    public const string WanLatencyFlag = "--wan-latency";

    public static AppHostOptions Parse(IReadOnlyList<string> args)
    {
        var prove = false;
        var wan = Environment.GetEnvironmentVariable("TS_WAN_LATENCY") is "1" or "true";
        var rest = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (string.Equals(arg, ProveFlag, StringComparison.Ordinal))
            {
                prove = true;
            }
            else if (string.Equals(arg, WanLatencyFlag, StringComparison.Ordinal))
            {
                wan = true;
            }
            else
            {
                rest.Add(arg);
            }
        }

        return new AppHostOptions(prove, wan, rest);
    }
}
