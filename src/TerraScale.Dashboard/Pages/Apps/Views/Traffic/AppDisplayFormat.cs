using System.Globalization;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Apps.Models;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traffic;

public static class AppDisplayFormat
{
    public static string Relative(DateTimeOffset at, DateTimeOffset now) =>
        AppFormat.RelativeTime(at, now);

    public static string Exact(DateTimeOffset at) =>
        at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    public static string ShortClock(DateTimeOffset at, string range) => range switch
    {
        "1h" or "6h" => at.ToUniversalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
        "24h" => at.ToUniversalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
        _ => at.ToUniversalTime().ToString("MM-dd", CultureInfo.InvariantCulture),
    };

    public static string Milliseconds(double ms)
    {
        if (!double.IsFinite(ms) || ms < 0)
        {
            return "—";
        }

        if (ms == 0)
        {
            return "0 ms";
        }

        if (ms < 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ms:0.##} ms");
        }

        if (ms < 100)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ms:0.#} ms");
        }

        if (ms >= 1000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ms / 1000:0.##} s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Round(ms):0} ms");
    }

    public static string Percent(double ratio)
    {
        if (!double.IsFinite(ratio) || ratio <= 0)
        {
            return "0%";
        }

        var pct = Math.Clamp(ratio * 100d, 0d, 100d);
        return pct < 1
            ? string.Create(CultureInfo.InvariantCulture, $"{pct:0.##}%")
            : string.Create(CultureInfo.InvariantCulture, $"{pct:0.#}%");
    }

    public static string ShortVersion(string version) => AppFormat.ShortVersion(version);

    public static string Localize(AppLocalizedText? text)
    {
        if (text is null)
        {
            return string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(text.En))
        {
            return text.En;
        }

        return string.IsNullOrWhiteSpace(text.PtBr) ? string.Empty : text.PtBr;
    }

    public static string SafeMountPath(string mount, string path)
    {
        var cleanMount = NormalizeUntrustedPath(mount);
        var cleanPath = NormalizeUntrustedPath(path);
        if (cleanMount == "(invalid path)" || cleanPath == "(invalid path)")
        {
            return "(invalid path)";
        }

        if (cleanMount == "/")
        {
            return cleanPath;
        }

        if (cleanPath == "/")
        {
            return cleanMount;
        }

        return cleanMount.TrimEnd('/') + cleanPath;
    }

    public static string NormalizeUntrustedPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "/";
        }

        var trimmed = value.Trim();
        if (!trimmed.StartsWith('/') || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return "(invalid path)";
        }

        if (trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains(':', StringComparison.Ordinal)
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Any(static c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return "(invalid path)";
        }

        return trimmed;
    }

    public static string PrettyJson(JsonElement element)
    {
        try
        {
            return JsonSerializer.Serialize(element, PrettyJsonOptions);
        }
        catch (JsonException)
        {
            return element.GetRawText();
        }
    }

    public static string AppendQuery(string url, params ReadOnlySpan<(string Name, string? Value)> query)
    {
        var result = url;
        foreach (var (name, value) in query)
        {
            if (value is not { Length: > 0 })
            {
                continue;
            }

            result += result.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            result += Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(value);
        }

        return result;
    }

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true,
    };
}
