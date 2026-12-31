using System.Text.Json;

namespace TerraScale.Hosting;

internal static class AppDeployment
{
    private const long MaxMs = 24 * 60 * 60 * 1000;

    internal static HostingError? Validate(AppDeployInfo? deploy)
    {
        if (deploy is null)
        {
            return null;
        }
        if (deploy.BuildMs is < 0 or > MaxMs || deploy.UploadMs is < 0 or > MaxMs || deploy.ElapsedMs is < 0 or > MaxMs)
        {
            return HostingError.Invalid("Use deployment times between 0 and 86,400,000 milliseconds.");
        }
        if (deploy.Commit is { } commit && (commit.Length is < 7 or > 64 || !commit.All(char.IsAsciiHexDigit)))
        {
            return HostingError.Invalid("Use a commit ID with 7 to 64 hexadecimal characters.");
        }
        if (deploy.Branch is { } branch && (branch.Length > 255 || branch.Any(char.IsControl)))
        {
            return HostingError.Invalid("Use a branch name with at most 255 characters and no control characters.");
        }
        return null;
    }

    internal static AppReleaseTimings Measure(TimeProvider time, long started, AppDeployInfo? deploy = null)
    {
        var activateMs = time.GetElapsedTime(started).Ticks / TimeSpan.TicksPerMillisecond;
        return new AppReleaseTimings(deploy?.BuildMs, deploy?.UploadMs, activateMs,
            (deploy?.ElapsedMs ?? 0) + activateMs, deploy?.BuildCached, deploy?.Commit, deploy?.Branch);
    }

    internal static AppReleaseTimings Promote(TimeProvider time, long started, AppReleaseTimings? preview) =>
        Measure(time, started, preview is null ? null : new AppDeployInfo(
            preview.BuildMs, preview.UploadMs, preview.TotalMs - preview.ActivateMs,
            preview.BuildCached, preview.Commit, preview.Branch));

    internal static AppReleaseTimings? Read(JsonElement item)
    {
        if (!item.TryGetProperty("timings", out var timings) || timings.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        try
        {
            return timings.Deserialize<AppReleaseTimings>(HostingJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
