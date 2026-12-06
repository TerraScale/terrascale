namespace TerraScale.AppHost;

internal sealed record AppHostOptions(bool WanLatency, IReadOnlyList<string> AspireArgs)
{
    public const string WanLatencyFlag = "--wan-latency";

    public static AppHostOptions Parse(IReadOnlyList<string> args)
    {
        var wan = Environment.GetEnvironmentVariable("TS_WAN_LATENCY") is "1" or "true";
        var rest = new List<string>(args.Count);
        foreach (var arg in args)
        {
            if (string.Equals(arg, WanLatencyFlag, StringComparison.Ordinal))
            {
                wan = true;
            }
            else
            {
                rest.Add(arg);
            }
        }

        return new AppHostOptions(wan, rest);
    }
}
