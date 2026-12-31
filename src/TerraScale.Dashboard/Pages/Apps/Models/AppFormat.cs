using System.Globalization;
using System.Text.Json;

namespace TerraScale.Dashboard.Pages.Apps.Models;

public static class AppFormat
{
    public static string RelativeTime(DateTimeOffset value, DateTimeOffset now)
    {
        var delta = now - value;
        var future = delta < TimeSpan.Zero;
        var span = future ? -delta : delta;

        if (span.TotalSeconds < 45)
        {
            return future ? "in under a minute" : "just now";
        }

        string amount;
        if (span.TotalMinutes < 60)
        {
            amount = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Max(1, Math.Round(span.TotalMinutes))}m");
        }
        else if (span.TotalHours < 24)
        {
            amount = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Max(1, Math.Round(span.TotalHours))}h");
        }
        else if (span.TotalDays < 30)
        {
            amount = string.Create(CultureInfo.InvariantCulture, $"{(int)Math.Max(1, Math.Round(span.TotalDays))}d");
        }
        else
        {
            return value.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return future ? $"in {amount}" : $"{amount} ago";
    }

    public static string ExactTime(DateTimeOffset value) => DashboardFormat.Date(value);

    public static string ShortVersion(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version[..Math.Min(version.Length, 12)];
    }

    public static string DisplayHost(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
        {
            return address;
        }

        var authority = uri.IsDefaultPort
            ? uri.Host
            : string.Create(CultureInfo.InvariantCulture, $"{uri.Host}:{uri.Port}");
        var path = uri.AbsolutePath.TrimEnd('/');
        return path.Length > 0 ? $"{authority}{path}" : authority;
    }

    public static string? SafeHttpUrl(string? raw)
    {
        if (raw is not { Length: > 0 } value || value.Any(char.IsControl))
        {
            return null;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.Host.Length > 0
            ? uri.AbsoluteUri
            : null;
    }

    public static long ReleaseSize(HostedReleaseInfo release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return Math.Max(0, release.ModuleBytes) + Math.Max(0, release.AssetBytes);
    }

    public static string ErrorRate(double rate)
    {
        var clamped = double.IsFinite(rate) ? Math.Clamp(rate, 0, 1) : 0;
        return clamped == 0 ? "0%" : string.Create(CultureInfo.InvariantCulture, $"{clamped * 100:0.##}%");
    }

    public static string ErrorRateDelta(double candidate, double baseline)
    {
        var delta = (double.IsFinite(candidate) ? candidate : 0) - (double.IsFinite(baseline) ? baseline : 0);
        if (Math.Abs(delta) < 0.0001)
        {
            return "0 pts";
        }

        var sign = delta > 0 ? "+" : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{delta * 100:0.##} pts");
    }

    public static string Duration(double ms)
    {
        if (!double.IsFinite(ms) || ms <= 0)
        {
            return "0 ms";
        }

        if (ms >= 60_000)
        {
            var seconds = (long)Math.Round(ms / 1000);
            return string.Create(CultureInfo.InvariantCulture, $"{seconds / 60} min {seconds % 60} s");
        }

        return ms >= 1000
            ? string.Create(CultureInfo.InvariantCulture, $"{ms / 1000:0.##} s")
            : string.Create(CultureInfo.InvariantCulture, $"{ms:0.#} ms");
    }

    public static string? ReleaseDatabaseSummary(JsonElement? manifest)
    {
        if (manifest is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }

        if (root.TryGetProperty("databases", out var dbs) && dbs.ValueKind == JsonValueKind.Object)
        {
            var names = dbs.EnumerateObject().Select(static p => p.Name).Take(4).ToArray();
            if (names.Length > 0)
            {
                return string.Join(", ", names);
            }
        }

        if (root.TryGetProperty("database", out var single) && single.ValueKind == JsonValueKind.String)
        {
            return single.GetString();
        }

        return null;
    }

    public static bool IsValidTenantId(string? tenantId) =>
        tenantId is { Length: >= 1 and <= 128 }
        && !tenantId.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c));
}
