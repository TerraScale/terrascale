using System.Reflection;
using TerraScale.Engine.Storage;

namespace TerraScale.Server.Infrastructure;

public sealed record TelemetryConfig(string Release)
{
    public static TelemetryConfig FromEnvironment() => new(
        Environment.GetEnvironmentVariable("TS_RELEASE")?.Trim() is { Length: > 0 } release ? release : AssemblyRelease());

    private static string AssemblyRelease()
    {
        var assembly = typeof(TelemetryConfig).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "0.0.0";
        return $"terrascale@{version}";
    }
}

internal static class FastRequestId
{
    public static string NewString(long unixTimeMilliseconds) => FastUlid.NewRequestId(unixTimeMilliseconds);
}
